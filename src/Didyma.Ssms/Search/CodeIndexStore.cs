using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Didyma.Core.Catalog;
using Didyma.Core.Search;
using Didyma.Ssms.Catalog;
using Didyma.Ssms.Options;
using Microsoft.Data.SqlClient;

namespace Didyma.Ssms.Search;

/// <summary>What a database's code index is doing.</summary>
internal enum IndexStatus
{
    NotStarted,
    Loading,
    Ready,
    Failed,
    Denied,
}

/// <param name="Percent">While Loading: how much of the code to read is in.</param>
/// <param name="Message">When Failed: why, never with the connection string.</param>
/// <param name="FromCache">When Ready: read from disk, not yet refreshed from the server this session.</param>
internal sealed record IndexState(IndexStatus Status, int Percent = 0, string? Message = null, bool FromCache = false)
{
    public static readonly IndexState NotStarted = new(IndexStatus.NotStarted);
    public static readonly IndexState Ready = new(IndexStatus.Ready);
    public static readonly IndexState ReadyFromCache = new(IndexStatus.Ready, FromCache: true);
    public static readonly IndexState Denied = new(IndexStatus.Denied);

    public static IndexState Loading(int percent) => new(IndexStatus.Loading, percent);

    public static IndexState Failed(string message) => new(IndexStatus.Failed, Message: message);
}

/// <summary>SQL Search's code indexes per server and login, kept for the SSMS session and on disk between sessions.</summary>
internal static class CodeIndexStore
{
    private static readonly ConcurrentDictionary<string, ServerIndex> Servers = new();
    private static readonly CancellationTokenSource Closing = new();

    /// <summary>One GZip file per server, login and database (see <see cref="CodeIndexSerializer.FileNameFor"/>).</summary>
    public static readonly string CacheDir = Path.Combine(CatalogStore.CacheRoot, "code");

    public static ServerIndex For(ConnectionSnapshot connection)
    {
        var index = Servers.GetOrAdd(connection.Key, _ => new ServerIndex(connection));
        index.Connection = connection;
        return index;
    }

    /// <summary>
    /// Called each time a query window gets focus: with SqlSearchIndexOnConnect on, the first time
    /// a server is seen its code is indexed in the background, the window's database first.
    /// </summary>
    public static void IndexOnConnect(ConnectionSnapshot connection)
    {
        if (UserSettings.Current.SqlSearchIndexOnConnect) For(connection).IndexOnConnect(connection.Database, Closing.Token);
    }

    /// <summary>Stops indexing started on connect; called as the package is disposed, when SSMS closes.</summary>
    public static void Stop()
    {
        try
        {
            Closing.Cancel();
        }
        catch (Exception ex)
        {
            Log.Error("SQL Search indexing could not be stopped.", ex);
        }
    }
}

/// <summary>
/// One server's code indexes. Each database is read first from its disk file (instant), then from
/// the server: everything the first time, afterwards only what changed since (by modify_date), two
/// databases at a time on connections of its own. "" stands for the server itself: its SQL Agent
/// job steps, which <see cref="CodeSearch"/> takes as a server-level index. A failed read keeps what
/// was cached and is tried again after 1, then 5, then 15 minutes; a denied one only when forced.
/// </summary>
internal sealed class ServerIndex
{
    /// <summary>The server-level "database" of SQL Agent job steps.</summary>
    public const string JobsKey = "";

    private static readonly string[] SystemDatabases = { "master", "tempdb", "model", "msdb" };
    private static readonly TimeSpan FreshFor = TimeSpan.FromSeconds(60);

    private volatile ConnectionSnapshot _connection;
    private readonly SemaphoreSlim _gate = new(2);
    private readonly SemaphoreSlim _diskGate = new(2);
    private readonly ConcurrentDictionary<string, CodeIndex> _indexes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, IndexState> _states = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _dueUtc = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _failures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (Task Task, bool Forced)> _running = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConditionalWeakTable<DatabaseCatalog, IReadOnlyList<CodeObject>> _names = new();
    private int _indexedOnConnect;

    public ServerIndex(ConnectionSnapshot connection) => _connection = connection;

    /// <summary>The latest connection to this server and login: a password may have changed since the first.</summary>
    public ConnectionSnapshot Connection
    {
        set => _connection = value;
    }

    /// <summary>A database's index or state changed (its name; <see cref="JobsKey"/> for job steps). Raised off the UI thread.</summary>
    public event Action<string>? Changed;

    /// <summary>The user databases the catalog lists (no master, tempdb, model or msdb); empty until the list is in.</summary>
    public IReadOnlyList<string> Databases =>
        CatalogStore.For(_connection).Databases?.Where(d => !IsSystem(d)).ToList() ?? (IReadOnlyList<string>)Array.Empty<string>();

    /// <summary>The database's index as it is now, from disk or the server; null before either.</summary>
    public CodeIndex? Get(string database) => _indexes.TryGetValue(database, out var index) ? index : null;

    public IndexState State(string database) => _states.TryGetValue(database, out var state) ? state : IndexState.NotStarted;

    /// <summary>The server's SQL Agent job steps; empty with SqlSearchIncludeJobs off or before they are read.</summary>
    public IReadOnlyList<CodeObject> Jobs =>
        UserSettings.Current.SqlSearchIncludeJobs && Get(JobsKey) is { } jobs ? jobs.Objects : Array.Empty<CodeObject>();

    /// <summary>
    /// A database's tables, views, routines and columns by name only, from its catalog. The first
    /// call for a catalog walks all its objects and columns, so call it off the UI thread; the
    /// result is kept per catalog instance, until that database is read again.
    /// </summary>
    public IReadOnlyList<CodeObject> NameOnly(DatabaseCatalog catalog) => _names.GetValue(catalog, c => CodeIndexLoader.NameOnly(c.Name, c));

    /// <summary>
    /// One search over what is in memory now, names from the catalog and code from the index, <paramref name="first"/>'s
    /// results before the other databases'. Call it off the UI thread.
    /// </summary>
    public SearchResult Find(SearchQuery query, string? first, CancellationToken ct)
    {
        var catalog = CatalogStore.For(_connection);
        var names = (query.Databases ?? Databases)
            .OrderBy(d => !string.Equals(d, first, StringComparison.OrdinalIgnoreCase))
            .ThenBy(d => d, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        var loaded = new Dictionary<string, DatabaseCatalog>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in catalog.LoadedDatabases) loaded[d.Name] = d; // on a case-sensitive server two may differ in case only
        // Databases picked by name are asked for; all of them come in the background.
        var catalogs = names.Select(n => query.Databases is not null ? catalog.GetDatabase(n) : loaded.TryGetValue(n, out var c) ? c : null).OfType<DatabaseCatalog>().ToList();
        // One not read yet still holds its place in the order.
        var indexes = names.Select(n => Get(n) ?? new CodeIndex(n, Array.Empty<CodeObject>(), default, 0)).ToList();
        if (query.Databases is null) indexes.Add(new CodeIndex(JobsKey, Jobs, default, 0));
        return CodeSearch.Find(indexes, catalogs.SelectMany(NameOnly), query, ct);
    }

    /// <summary>
    /// Refreshes these databases (null: every one in <see cref="Databases"/>, and the job steps with
    /// SqlSearchIncludeJobs on). Unless <paramref name="force"/>, one refreshed in the last 60 s, one
    /// whose last read failed and is not due again yet, and one denied this session are left as they
    /// are. One already refreshing is waited for, not read twice. Failures and denials end up in
    /// <see cref="State"/>; only cancellation throws.
    /// </summary>
    public Task RefreshAsync(IEnumerable<string>? databases, bool force, CancellationToken ct) => Task.Run(async () =>
    {
        var names = databases?.ToList() ?? await AllDatabasesAsync(ct).ConfigureAwait(false);
        if (databases is null && UserSettings.Current.SqlSearchIncludeJobs) names.Add(JobsKey);
        await Task.WhenAll(names.Distinct(StringComparer.OrdinalIgnoreCase).Select(d => RefreshOneAsync(d, force, ct))).ConfigureAwait(false);
    }, ct);

    /// <summary>Once per session: the window's database first, then the rest, after the catalog's own first reads.</summary>
    public void IndexOnConnect(string? database, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _indexedOnConnect, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await CatalogStore.For(_connection).WaitForPendingAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
                if (database is not null && !IsSystem(database)) await RefreshAsync(new[] { database }, false, ct).ConfigureAwait(false);
                await RefreshAsync(null, false, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // SSMS is closing.
            }
            catch (Exception ex)
            {
                Log.Error($"SQL Search could not index {_connection.ServerName}.", ex);
            }
        }, ct);
    }

    private static bool IsSystem(string database) => SystemDatabases.Contains(database, StringComparer.OrdinalIgnoreCase);

    private async Task<List<string>> AllDatabasesAsync(CancellationToken ct)
    {
        var catalog = CatalogStore.For(_connection);
        if (catalog.Databases is null) await catalog.WaitForPendingAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        return Databases.ToList();
    }

    private async Task RefreshOneAsync(string database, bool force, CancellationToken ct)
    {
        while (true)
        {
            Task task;
            bool enough;
            lock (_running)
            {
                if (!_running.TryGetValue(database, out var running))
                {
                    if (!force && (State(database).Status == IndexStatus.Denied || _dueUtc.TryGetValue(database, out var due) && DateTime.UtcNow < due)) return;
                    _running[database] = running = (Task.Run(() => RunAsync(database, force, ct)), force);
                }

                (task, enough) = (running.Task, running.Forced || !force);
            }

            var cancelled = new TaskCompletionSource<bool>();
            using (ct.Register(() => cancelled.TrySetResult(true)))
            {
                await Task.WhenAny(task, cancelled.Task).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            if (!task.IsCanceled && enough) return;
            // Whoever started it gave up, or did not ask for as much; read it again for this caller.
        }
    }

    private async Task RunAsync(string database, bool force, CancellationToken ct)
    {
        try
        {
            var path = Path.Combine(CodeIndexStore.CacheDir, CodeIndexSerializer.FileNameFor(_connection.Key, database) + ".code");
            if (!_indexes.ContainsKey(database))
            {
                // Decompressing is CPU-bound: two files at a time, not one thread per database at once.
                await _diskGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (ReadDisk(path) is { } cached)
                    {
                        _indexes[database] = cached;
                        SetState(database, IndexState.ReadyFromCache, changed: true);
                    }
                }
                finally
                {
                    _diskGate.Release();
                }
            }

            CodeIndex? toWrite;
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                toWrite = await RefreshFromServerAsync(database, path, force, ct).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }

            // After the gate: the next database's server read need not wait for this file.
            if (toWrite is not null) WriteDisk(path, toWrite);
        }
        finally
        {
            lock (_running) _running.Remove(database);
        }
    }

    /// <summary>Reads what changed from the server and publishes it; returns the new index for the disk, or null when there is none.</summary>
    private async Task<CodeIndex?> RefreshFromServerAsync(string database, string path, bool force, CancellationToken ct)
    {
        var before = State(database);
        var jobs = database == JobsKey;
        try
        {
            var builder = new SqlConnectionStringBuilder(_connection.ConnectionString)
            {
                InitialCatalog = jobs ? "msdb" : database,
                ApplicationName = "Didyma SQL Search",
                ConnectTimeout = 15,
                // A pooled one would stay in the database for minutes, in the way of a restore.
                Pooling = false,
            };
            using var connection = new SqlConnection(builder.ConnectionString);
            await connection.OpenAsync(ct).ConfigureAwait(false);
            var cached = Get(database);
            var index = jobs
                ? await CodeIndexLoader.RefreshJobsAsync(connection, cached, ct).ConfigureAwait(false)
                : await CodeIndexLoader.RefreshAsync(connection, database, cached, p => SetState(database, IndexState.Loading(p)), ct, hiddenToo: force).ConfigureAwait(false);
            var changed = !ReferenceEquals(index, cached);
            if (changed) _indexes[database] = index;
            _failures.TryRemove(database, out _);
            _dueUtc[database] = DateTime.UtcNow + FreshFor;
            SetState(database, IndexState.Ready, changed);
            return changed ? index : null;
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // SqlClient reports a cancelled command as a SqlException; either way, as it was.
            SetState(database, before);
            throw new OperationCanceledException(ct);
        }
        catch (SqlException ex) when (CodeIndexErrors.IsDenied(ex.Errors.Cast<SqlError>().Select(e => e.Number), msdb: jobs))
        {
            _indexes.TryRemove(database, out _);
            DeleteDisk(path);
            SetState(database, IndexState.Denied, changed: true);
            Log.Info($"SQL Search: {Describe(database)} on {_connection.ServerName} is not readable for this login ({ex.Number}).");
            return null;
        }
        catch (Exception ex)
        {
            // What was cached stays, in memory and on disk; a server that is down costs a 15 s timeout per try.
            var failures = _failures.AddOrUpdate(database, 1, (_, n) => n + 1);
            _dueUtc[database] = DateTime.UtcNow + CodeIndexErrors.RetryAfter(failures);
            SetState(database, IndexState.Failed(ex.Message));
            Log.Info($"SQL Search could not index {Describe(database)} on {_connection.ServerName}: {ex.Message}");
            return null;
        }
    }

    private static string Describe(string database) => database == JobsKey ? "SQL Agent jobs" : database;

    private void SetState(string database, IndexState state, bool changed = false)
    {
        var old = State(database);
        _states[database] = state;
        if (!changed && Equals(old, state)) return;
        foreach (var handler in Changed?.GetInvocationList() ?? Array.Empty<Delegate>())
        {
            try
            {
                ((Action<string>)handler)(database);
            }
            catch (Exception ex)
            {
                Log.Error("A SQL Search listener failed.", ex);
            }
        }
    }

    private static CodeIndex? ReadDisk(string path)
    {
        if (!UserSettings.Current.DiskCache || !File.Exists(path)) return null;
        try
        {
            using var stream = File.OpenRead(path);
            return CodeIndexSerializer.Read(stream);
        }
        catch (Exception ex)
        {
            Log.Info($"A SQL Search cache file could not be read; its database is indexed again: {ex.Message}");
            return null;
        }
    }

    /// <summary>Written beside, then swapped in, so a crash mid-write never leaves half a file.</summary>
    private static void WriteDisk(string path, CodeIndex index)
    {
        if (!UserSettings.Current.DiskCache) return;
        var temp = path + ".tmp";
        try
        {
            Directory.CreateDirectory(CodeIndexStore.CacheDir);
            using (var stream = File.Create(temp))
            {
                CodeIndexSerializer.Write(stream, index);
            }

            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
        }
        catch (Exception ex)
        {
            Log.Info($"SQL Search could not cache {Describe(index.Database)}: {ex.Message}");
            if (File.Exists(temp)) DeleteDisk(temp);
        }
    }

    private static void DeleteDisk(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex)
        {
            Log.Info($"A SQL Search cache file could not be deleted: {ex.Message}");
        }
    }
}
