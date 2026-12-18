using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Didyma.Core.Catalog;
using Didyma.Core.Completion;
using Microsoft.Data.SqlClient;

namespace Didyma.Ssms.Catalog;

/// <summary>Catalogs per server and login, kept for the SSMS session until Reload Catalog clears them.</summary>
internal static class CatalogStore
{
    private static readonly ConcurrentDictionary<string, ServerCatalog> Servers = new();

    public static readonly string CacheRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Didyma", "catalog");

    public static ServerCatalog For(ConnectionSnapshot connection) =>
        Servers.GetOrAdd(connection.Key, key => new ServerCatalog(connection.ServerName, connection.ConnectionString, connection.Database,
            Path.Combine(CacheRoot, CatalogSerializer.FileNameFor(key))));

    /// <summary>The indexes of a table or view of any server's catalog; null for anything else (a #temp table, a linked server's table).</summary>
    public static async Task<IReadOnlyList<IndexInfo>?> IndexesAsync(DbObject table)
    {
        foreach (var server in Servers.Values)
        {
            if (await server.IndexesAsync(table).ConfigureAwait(false) is { } indexes) return indexes;
        }

        return null;
    }

    /// <summary>Forgets every catalog, on disk too, so the next completion reads the servers afresh.</summary>
    public static void Clear()
    {
        Servers.Clear();
        try
        {
            if (Directory.Exists(CacheRoot)) Directory.Delete(CacheRoot, recursive: true);
        }
        catch (Exception ex)
        {
            Log.Error("The catalog cache could not be deleted.", ex);
        }
    }
}

/// <summary>
/// One server's catalog. Every getter answers at once with what is in memory: first what the
/// disk cache of the last session held, then what this session reads from the server. Each piece
/// is read from the server once per session:
/// <list type="bullet">
/// <item>what completion asks for jumps the queue (four at a time);</item>
/// <item>every other database is read in the background, two at a time, so later lists are instant;</item>
/// <item>linked servers have their own two lanes, so one that is down cannot hold up the rest.</item>
/// </list>
/// A failed read is logged and remembered as empty: one attempt per session, not one per keystroke.
/// </summary>
internal sealed class ServerCatalog : ICatalogSource
{
    private static readonly IReadOnlyList<string> NoNames = Array.Empty<string>();
    private static readonly IReadOnlyList<ColumnInfo> NoColumns = Array.Empty<ColumnInfo>();
    private static readonly IReadOnlyList<IndexInfo> NoIndexes = Array.Empty<IndexInfo>();

    private readonly string _server;
    private readonly string _connectionString;
    private readonly string? _homeDatabase;
    private readonly string _cacheDir;
    private readonly SemaphoreSlim _demand = new(4);
    private readonly SemaphoreSlim _linked = new(2);
    private readonly ConcurrentDictionary<string, object> _results = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task> _loads = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task> _demandLoads = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<string> _prefetch = new();
    private int _prefetchWorkers;
    private volatile bool _prefetchAll;

    public ServerCatalog(string server, string connectionString, string? homeDatabase, string cacheDir)
    {
        _server = server;
        _connectionString = connectionString;
        _homeDatabase = homeDatabase;
        _cacheDir = cacheDir;
        _ = Task.Run(LoadCache);
    }

    public IReadOnlyList<string>? Databases => Get("dbs", _demand, null, CatalogLoader.LoadDatabaseNamesAsync, NoNames);

    public IReadOnlyList<string>? LinkedServers => Get("linked", _demand, null, CatalogLoader.LoadLinkedServersAsync, NoNames);

    public DatabaseCatalog? GetDatabase(string name)
    {
        if (_results.TryGetValue("dbs", out var known) && !((IReadOnlyList<string>)known).Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            return Empty(name); // a USE of a database that does not exist, or that the login cannot open
        }

        return Get("db:" + name, _demand, name, (c, t) => CatalogLoader.LoadDatabaseAsync(c, name, t), Empty(name));
    }

    public IReadOnlyList<string>? GetLinkedDatabases(string server) =>
        Get("ldbs:" + server, _linked, null, (c, t) => CatalogLoader.LoadLinkedDatabaseNamesAsync(c, server, t), NoNames);

    public DatabaseCatalog? GetLinkedDatabase(string server, string database) =>
        Get($"ldb:{server}|{database}", _linked, null, (c, t) => CatalogLoader.LoadLinkedDatabaseAsync(c, server, database, t), Empty(database));

    public IReadOnlyList<ColumnInfo>? GetLinkedColumns(string server, string database, string schema, string table) =>
        Get($"lcol:{server}|{database}|{schema}|{table}", _linked, null,
            (c, t) => CatalogLoader.LoadLinkedColumnsAsync(c, server, database, schema, table, t), NoColumns);

    /// <summary>
    /// Reads these databases (or, for <see cref="SchemaChanges.DatabaseList"/>, the list of databases)
    /// again in the background; completion keeps answering from the old ones until the new ones are in.
    /// </summary>
    public void Refresh(IEnumerable<string> databases)
    {
        foreach (var name in databases)
        {
            foreach (var index in _loads.Keys.Where(k => k.StartsWith($"idx:{name}|", StringComparison.OrdinalIgnoreCase)))
            {
                _loads.TryRemove(index, out _);
                _results.TryRemove(index, out _);
            }

            var key = name == SchemaChanges.DatabaseList ? "dbs" : "db:" + name;
            _loads[key] = name == SchemaChanges.DatabaseList
                ? Task.Run(() => LoadAsync(key, _demand, null, CatalogLoader.LoadDatabaseNamesAsync, NoNames))
                : Task.Run(() => LoadAsync(key, _demand, name, (c, t) => CatalogLoader.LoadDatabaseAsync(c, name, t), Empty(name)));
            Log.Info($"{_server}: {(key == "dbs" ? "the database list" : name)} changed; reading it again.");
        }
    }

    /// <summary>
    /// A table's or view's indexes, read the first time it is shown and kept until its database is
    /// read again; a whole database's indexes at once would add about half to its catalog's read.
    /// Null when the object is not in one of this server's databases. Completes at once when read.
    /// </summary>
    public async Task<IReadOnlyList<IndexInfo>?> IndexesAsync(DbObject table)
    {
        if (table.Kind is not (ObjectKind.Table or ObjectKind.View) || DatabaseOf(table) is not { } database) return null;
        var key = $"idx:{database}|{table.Schema}|{table.Name}";
        await _loads.GetOrAdd(key, _ => Task.Run(() => LoadAsync(key, null, database,
            (c, t) => CatalogLoader.LoadIndexesAsync(c, database, table.Schema, table.Name, t), NoIndexes))).ConfigureAwait(false);
        return _results.TryGetValue(key, out var value) ? (IReadOnlyList<IndexInfo>)value : NoIndexes;
    }

    /// <summary>The databases in memory now, read this session or from the disk cache; asks for none.</summary>
    public IReadOnlyList<DatabaseCatalog> LoadedDatabases => _results
        .Where(r => r.Key.StartsWith("db:", StringComparison.Ordinal))
        .Select(r => (DatabaseCatalog)r.Value)
        .ToList();

    /// <summary>A list item knows its object, not its database: the database is the loaded one that holds this very object.</summary>
    private string? DatabaseOf(DbObject o) => LoadedDatabases.FirstOrDefault(d => ReferenceEquals(d.Find(o.Schema, o.Name), o))?.Name;

    /// <summary>
    /// Reads every database in the background, behind what completion asks for, even with the
    /// Prefetch setting off: the assistant searches them all. Once the list is in, if it is not yet.
    /// </summary>
    public void PrefetchAll()
    {
        if (_prefetchAll) return;
        _prefetchAll = true;
        if (Databases is { } databases) QueuePrefetch(databases);
    }

    /// <summary>Starts reading what a query window will ask for first, before anything is typed.</summary>
    public void Prewarm(string? database)
    {
        _ = Databases;
        _ = LinkedServers;
        if (database is not null) GetDatabase(database);
    }

    /// <summary>Waits until what completion asked for is in, or the timeout passes. Background reads are not waited for.</summary>
    public async Task WaitForPendingAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var pending = _demandLoads.Values.Where(t => !t.IsCompleted).ToArray();
        if (pending.Length > 0)
        {
            await Task.WhenAny(Task.WhenAll(pending), Task.Delay(timeout, cancellationToken)).ConfigureAwait(false);
        }
    }

    private static DatabaseCatalog Empty(string name) => new(name, Array.Empty<DbObject>(), Array.Empty<ForeignKey>());

    private T? Get<T>(string key, SemaphoreSlim gate, string? database, Func<DbConnection, CancellationToken, Task<T>> load, T onFailure)
        where T : class
    {
        var task = _loads.GetOrAdd(key, _ => Task.Run(() => LoadAsync(key, gate, database, load, onFailure)));
        _demandLoads.TryAdd(key, task);
        return _results.TryGetValue(key, out var value) ? (T)value : null;
    }

    private async Task LoadAsync<T>(string key, SemaphoreSlim? gate, string? database, Func<DbConnection, CancellationToken, Task<T>> load, T onFailure)
        where T : class
    {
        var watch = Stopwatch.StartNew();
        if (gate is not null) await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var result = await LoadWithFallbackAsync(database, load).ConfigureAwait(false);
            _results[key] = result;
            WriteCache(key, result);
            if (key == "dbs") Log.Info($"{_server}: {((IReadOnlyList<string>)result).Count} databases ({watch.ElapsedMilliseconds} ms).");
            if (key == "linked") Log.Info($"{_server}: {((IReadOnlyList<string>)result).Count} linked servers ({watch.ElapsedMilliseconds} ms).");
        }
        catch (Exception ex)
        {
            // A cached value from the last session is better than nothing; otherwise remember the failure.
            _results.TryAdd(key, onFailure);
            Log.Info($"Could not read {key} on {_server}: {ex.Message}");
        }
        finally
        {
            gate?.Release();
        }

        OnLoaded(key);
    }

    /// <summary>
    /// Server-wide lists are read from the query window's database, which also works for an Azure
    /// SQL Database user who cannot open master; each database is read through a connection to
    /// itself, since Azure SQL Database cannot reach across databases.
    /// </summary>
    private async Task<T> LoadWithFallbackAsync<T>(string? database, Func<DbConnection, CancellationToken, Task<T>> load)
    {
        var catalogs = database is not null ? new[] { database } : new[] { _homeDatabase ?? "master", "master" }.Distinct().ToArray();
        for (var i = 0; ; i++)
        {
            try
            {
                var builder = new SqlConnectionStringBuilder(_connectionString) { InitialCatalog = catalogs[i] };
                using var connection = new SqlConnection(builder.ConnectionString);
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                await connection.OpenAsync(timeout.Token).ConfigureAwait(false);
                return await load(connection, timeout.Token).ConfigureAwait(false);
            }
            catch when (i + 1 < catalogs.Length)
            {
                // Try the next database.
            }
        }
    }

    /// <summary>After the lists come in, read what hangs off them: every database in the background, every linked server's databases.</summary>
    private void OnLoaded(string key)
    {
        if (key == "dbs" && _results.TryGetValue(key, out var dbs)) QueuePrefetch((IReadOnlyList<string>)dbs);
        if (key == "linked" && _results.TryGetValue(key, out var linked))
        {
            foreach (var server in (IReadOnlyList<string>)linked) GetLinkedDatabases(server);
        }
    }

    private void QueuePrefetch(IReadOnlyList<string> databases)
    {
        if (!_prefetchAll && !Options.UserSettings.Current.PrefetchDatabases) return;
        foreach (var name in databases) _prefetch.Enqueue(name);
        while (Interlocked.CompareExchange(ref _prefetchWorkers, 0, 0) < 2)
        {
            Interlocked.Increment(ref _prefetchWorkers);
            _ = Task.Run(PrefetchWorkerAsync);
        }
    }

    private async Task PrefetchWorkerAsync()
    {
        try
        {
            while (_prefetch.TryDequeue(out var name))
            {
                var key = "db:" + name;
                // Registered only when this worker starts it, so a database completion asks for meanwhile never queues behind the prefetch.
                if (_loads.ContainsKey(key)) continue;
                var task = _loads.GetOrAdd(key, _ => Task.Run(() => LoadAsync(key, null, name,
                    (c, t) => CatalogLoader.LoadDatabaseAsync(c, name, t), Empty(name))));
                await task.ConfigureAwait(false);
            }
        }
        finally
        {
            Interlocked.Decrement(ref _prefetchWorkers);
        }
    }

    private void LoadCache()
    {
        try
        {
            if (!Options.UserSettings.Current.DiskCache || !Directory.Exists(_cacheDir)) return;
            var watch = Stopwatch.StartNew();
            foreach (var file in Directory.EnumerateFiles(_cacheDir))
            {
                var key = KeyFromFile(file);
                if (key is null) continue;
                object? value = file.EndsWith(".list", StringComparison.Ordinal)
                    ? File.ReadAllLines(file)
                    : ReadCatalog(file);
                if (value is not null) _results.TryAdd(key, value); // never over a fresh read
            }

            Log.Info($"{_server}: catalog cache read ({_results.Count} parts, {watch.ElapsedMilliseconds} ms).");
            if (_results.TryGetValue("dbs", out var dbs)) QueuePrefetch((IReadOnlyList<string>)dbs);
        }
        catch (Exception ex)
        {
            Log.Error("The catalog cache could not be read; it is rebuilt from the server.", ex);
        }
    }

    private static DatabaseCatalog? ReadCatalog(string file)
    {
        using var stream = File.OpenRead(file);
        return CatalogSerializer.Read(stream);
    }

    private void WriteCache(string key, object value)
    {
        if (!Options.UserSettings.Current.DiskCache || key.StartsWith("lcol:", StringComparison.Ordinal) || key.StartsWith("idx:", StringComparison.Ordinal)) return; // read per table, as used; not worth a file each
        try
        {
            Directory.CreateDirectory(_cacheDir);
            var path = Path.Combine(_cacheDir, CatalogSerializer.FileNameFor(key) + (value is DatabaseCatalog ? ".cat" : ".list"));
            var temp = path + ".tmp";
            if (value is DatabaseCatalog catalog)
            {
                using var stream = File.Create(temp);
                CatalogSerializer.Write(stream, catalog);
            }
            else
            {
                File.WriteAllLines(temp, (IReadOnlyList<string>)value);
            }

            if (File.Exists(path)) File.Delete(path);
            File.Move(temp, path);
            File.WriteAllText(Path.Combine(_cacheDir, CatalogSerializer.FileNameFor(key) + ".key"), key);
        }
        catch (Exception ex)
        {
            Log.Info($"Could not cache {key}: {ex.Message}");
        }
    }

    /// <summary>Each cached part has a .key file beside it holding its key in plain text.</summary>
    private static string? KeyFromFile(string file)
    {
        if (!(file.EndsWith(".cat", StringComparison.Ordinal) || file.EndsWith(".list", StringComparison.Ordinal))) return null;
        var keyFile = Path.ChangeExtension(file, ".key");
        return File.Exists(keyFile) ? File.ReadAllText(keyFile) : null;
    }
}
