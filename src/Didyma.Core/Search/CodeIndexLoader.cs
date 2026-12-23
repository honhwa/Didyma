using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Didyma.Core.Catalog;

namespace Didyma.Core.Search;

/// <summary>
/// Builds and refreshes one database's <see cref="CodeIndex"/> through any open <see cref="DbConnection"/>
/// pointed at that database, reads the server's SQL Agent job steps, and turns a catalog's names
/// into name-only <see cref="CodeObject"/>s.
/// </summary>
public static class CodeIndexLoader
{
    private const int CommandTimeoutSeconds = 60;

    /// <summary>
    /// Brings <paramref name="cached"/> up to date with the connection's database: with no cache,
    /// reads every object; otherwise reads every object_id and modify_date, then only the objects that
    /// are new or changed, and drops the ones that are gone. Returns <paramref name="cached"/> itself
    /// when nothing changed. <paramref name="progress"/> gets 0 when object code starts being read and
    /// then each new whole percent (at most 99) as rows come in; it is never called when nothing changed.
    /// With <paramref name="hiddenToo"/>, objects whose code could not be read before are read again.
    /// </summary>
    public static async Task<CodeIndex> RefreshAsync(DbConnection connection, string database, CodeIndex? cached, Action<int>? progress, CancellationToken ct, bool hiddenToo = false)
    {
        var current = await ReadModifyDatesAsync(connection, ct).ConfigureAwait(false);
        if (cached is null)
        {
            var all = await ReadModulesAsync(connection, CodeIndexSql.Modules, database, current.Count, progress, ct).ConfigureAwait(false);
            return new CodeIndex(database, all, DateTime.UtcNow, CodeIndexSerializer.FormatVersion);
        }

        var (changed, removed) = CodeIndexDiff.Compare(cached, current, hiddenToo);
        if (changed.Count == 0 && removed.Count == 0) return cached;
        var fetched = changed.Count == 0
            ? new List<CodeObject>()
            : await ReadModulesAsync(connection, CodeIndexSql.ModulesById(changed), database, changed.Count, progress, ct).ConfigureAwait(false);
        return Merge(cached, changed.Concat(removed), fetched, DateTime.UtcNow);
    }

    /// <summary>
    /// <paramref name="cached"/>'s objects without the ids in <paramref name="drop"/> (changed or gone),
    /// plus <paramref name="fetched"/>, each replacing any cached object with its id. <paramref name="cached"/>
    /// itself when that changes nothing: an id the diff saw but the read did not return, and that was not cached.
    /// </summary>
    public static CodeIndex Merge(CodeIndex cached, IEnumerable<long> drop, IReadOnlyList<CodeObject> fetched, DateTime refreshedUtc)
    {
        var dropped = new HashSet<long>(drop);
        dropped.UnionWith(fetched.Select(o => o.ObjectId));
        var objects = cached.Objects.Where(o => !dropped.Contains(o.ObjectId)).Concat(fetched).ToList();
        return fetched.Count == 0 && objects.Count == cached.Objects.Count
            ? cached
            : new CodeIndex(cached.Database, objects, refreshedUtc, CodeIndexSerializer.FormatVersion);
    }

    /// <summary>
    /// Every SQL Agent job step on the server (<see cref="CodeIndexSql.Jobs"/>), through any connection
    /// that can read msdb, as a server-level index (database ""); <paramref name="cached"/> itself when
    /// no step was added, removed or modified.
    /// </summary>
    public static async Task<CodeIndex> RefreshJobsAsync(DbConnection connection, CodeIndex? cached, CancellationToken ct)
    {
        using var command = Command(connection, CodeIndexSql.Jobs);
        using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return JobsIndex(cached, await ReadJobStepsAsync(reader, ct).ConfigureAwait(false), DateTime.UtcNow);
    }

    /// <summary><paramref name="steps"/> as the server-level index, or <paramref name="cached"/> when it holds the same steps with the same modify dates.</summary>
    internal static CodeIndex JobsIndex(CodeIndex? cached, IReadOnlyList<CodeObject> steps, DateTime refreshedUtc)
    {
        if (cached is not null)
        {
            var (changed, removed) = CodeIndexDiff.Compare(cached, steps.Select(s => (s.ObjectId, s.Modified)).ToList());
            if (changed.Count == 0 && removed.Count == 0) return cached;
        }

        return new CodeIndex("", steps, refreshedUtc, CodeIndexSerializer.FormatVersion);
    }

    /// <summary>
    /// <see cref="CodeIndexSql.Jobs"/>' rows as server-level objects: database and schema "", the step's
    /// name, the job's name as parent, the step's command as definition.
    /// </summary>
    internal static async Task<IReadOnlyList<CodeObject>> ReadJobStepsAsync(DbDataReader reader, CancellationToken ct)
    {
        var steps = new List<CodeObject>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            steps.Add(new CodeObject(JobStepId(reader.GetGuid(0), reader.GetInt32(2)), "", "", reader.GetString(3), CodeKind.JobStep,
                reader.GetString(1), reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetDateTime(7)));
        }

        return steps;
    }

    /// <summary>
    /// A job step's <see cref="CodeObject.ObjectId"/>: the first 8 bytes of a SHA-256 of its job_id and
    /// step_id with the sign bit set, so it is the same on every read and never equals a database
    /// object's id, which is never negative. SHA-256 rather than MD5, which throws where Windows enforces FIPS.
    /// </summary>
    public static long JobStepId(Guid jobId, int stepId)
    {
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(jobId.ToByteArray().Concat(BitConverter.GetBytes(stepId)).ToArray());
        return BitConverter.ToInt64(hash, 0) | long.MinValue;
    }

    /// <summary>
    /// A catalog's tables, views, procedures and functions, and its tables' and views' columns, as
    /// name-only objects of <paramref name="database"/> (ObjectId 0, no definition). A column's
    /// schema is its table's and its parent "schema.table". Synonyms are left out.
    /// </summary>
    public static IReadOnlyList<CodeObject> NameOnly(string database, DatabaseCatalog catalog)
    {
        var objects = new List<CodeObject>();
        foreach (var o in catalog.Objects)
        {
            CodeKind? kind = o.Kind switch
            {
                ObjectKind.Table => CodeKind.Table,
                ObjectKind.View => CodeKind.View,
                ObjectKind.Procedure => CodeKind.Procedure,
                ObjectKind.ScalarFunction or ObjectKind.TableFunction => CodeKind.Function,
                _ => null,
            };
            if (kind is null) continue;
            objects.Add(new CodeObject(0, database, o.Schema, o.Name, kind.Value, null, null, default));
            if (kind is not (CodeKind.Table or CodeKind.View)) continue;
            var parent = o.Schema + "." + o.Name;
            foreach (var column in o.Columns)
            {
                objects.Add(new CodeObject(0, database, o.Schema, column.Name, CodeKind.Column, parent, null, default));
            }
        }

        return objects;
    }

    private static async Task<List<(long Id, DateTime Modified)>> ReadModifyDatesAsync(DbConnection connection, CancellationToken ct)
    {
        var rows = new List<(long, DateTime)>();
        using var command = Command(connection, CodeIndexSql.ModifyDates);
        using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add((reader.GetInt64(0), reader.GetDateTime(1)));
        }

        return rows;
    }

    /// <summary>Reads <see cref="CodeIndexSql.Modules"/>-shaped rows from every result set of <paramref name="sql"/>.</summary>
    private static async Task<List<CodeObject>> ReadModulesAsync(DbConnection connection, string sql, string database, int expected, Action<int>? progress, CancellationToken ct)
    {
        progress?.Invoke(0);
        var reported = 0;
        var objects = new List<CodeObject>(expected);
        using var command = Command(connection, sql);
        using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        do
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                objects.Add(new CodeObject(reader.GetInt64(0), database, reader.GetString(1), reader.GetString(2), (CodeKind)reader.GetByte(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetDateTime(5)));
                var percent = Math.Min(99, objects.Count * 100 / Math.Max(1, expected));
                if (percent > reported)
                {
                    reported = percent;
                    progress?.Invoke(percent);
                }
            }
        } while (await reader.NextResultAsync(ct).ConfigureAwait(false));

        return objects;
    }

    private static DbCommand Command(DbConnection connection, string sql)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = CommandTimeoutSeconds;
        return command;
    }
}
