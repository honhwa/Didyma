using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Didyma.Core.Search;

/// <summary>
/// The SQL for indexing a server's T-SQL code: run per database (against whatever database the
/// connection is pointed at, via <see cref="Modules"/>, <see cref="ModifyDates"/> and
/// <see cref="ModulesById"/>) and once for the whole server (<see cref="Jobs"/>, against msdb).
/// Every text starts by setting READ UNCOMMITTED, so indexing never blocks or is blocked by other
/// work on the server.
/// </summary>
/// <remarks>
/// <see cref="Modules"/> and <see cref="ModifyDates"/> return the same rows, keyed by object_id: one
/// row per T-SQL module (view, procedure, function or DML trigger, from sys.sql_modules), database
/// DDL trigger (sys.triggers, parent_class = 0 — a DDL trigger has no row of its own in sys.objects,
/// only in sys.triggers and sys.sql_modules), check constraint, default constraint and computed
/// column. object_id is a bigint throughout, since a computed column has no object_id of its own and
/// uses a synthetic one (its parent table's object_id times 65536 plus its column_id) that plain int
/// arithmetic could overflow on a long-lived database.
/// <see cref="Modules"/>'s columns, in order: object_id (bigint), schema (nvarchar), name (nvarchar),
/// kind (tinyint, a <see cref="CodeKind"/> ordinal), parent (nvarchar, null except for constraints and
/// computed columns), modify_date (datetime2), definition (nvarchar(max), null when encrypted).
/// <see cref="ModifyDates"/> has only object_id and modify_date, for a cheap refresh check.
/// </remarks>
public static class CodeIndexSql
{
    private const string Isolation = "SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;";

    /// <summary>Every indexable module, DDL trigger, constraint and computed column of the current database.</summary>
    public static string Modules { get; } = Isolation + "\n" + ModulesBody(withDetail: true) + ";";

    /// <summary>The same rows as <see cref="Modules"/>, but only their object_id and modify_date.</summary>
    public static string ModifyDates { get; } = Isolation + "\n" + ModulesBody(withDetail: false) + ";";

    /// <summary>
    /// Every SQL Agent job step on the server: job_id, job name, step_id, step name, subsystem,
    /// command, the step's database_name (empty string when it names none) and the job's
    /// date_modified (a step carries no modify date of its own; editing one bumps its job's).
    /// </summary>
    public static string Jobs { get; } = Isolation + @"
SELECT j.job_id, j.name, s.step_id, s.step_name, s.subsystem, s.command, s.database_name, j.date_modified
FROM msdb.dbo.sysjobs AS j
JOIN msdb.dbo.sysjobsteps AS s ON s.job_id = j.job_id
ORDER BY j.name, s.step_id;";

    /// <summary>
    /// <see cref="Modules"/>, filtered to these object ids: one SELECT per batch of at most 500 ids
    /// (comfortably under the IN-list limits of older servers), each a result set in the same column
    /// order as <see cref="Modules"/>. Just the isolation-level statement when <paramref name="ids"/> has no ids.
    /// </summary>
    public static string ModulesById(IEnumerable<long> ids)
    {
        var sb = new StringBuilder(Isolation);
        foreach (var batch in Batch(ids.Distinct(), 500))
        {
            sb.Append("\nSELECT * FROM (\n").Append(ModulesBody(withDetail: true))
              .Append("\n) AS objects WHERE object_id IN (").Append(string.Join(",", batch.Select(Inv))).Append(");");
        }

        return sb.ToString();
    }

    private static string ModulesBody(bool withDetail)
    {
        var modules = withDetail
            ? $@"SELECT CAST(o.object_id AS bigint) AS object_id, s.name AS [schema], o.name AS name,
       CAST(CASE o.type
           WHEN 'V' THEN {Inv((int)CodeKind.View)}
           WHEN 'P' THEN {Inv((int)CodeKind.Procedure)}
           WHEN 'FN' THEN {Inv((int)CodeKind.Function)}
           WHEN 'IF' THEN {Inv((int)CodeKind.Function)}
           WHEN 'TF' THEN {Inv((int)CodeKind.Function)}
           WHEN 'TR' THEN {Inv((int)CodeKind.Trigger)}
       END AS tinyint) AS kind,
       CAST(NULL AS nvarchar(258)) AS parent, o.modify_date AS modify_date, m.definition AS definition
FROM sys.sql_modules AS m
JOIN sys.objects AS o ON o.object_id = m.object_id
JOIN sys.schemas AS s ON s.schema_id = o.schema_id
WHERE o.type IN ('V','P','FN','IF','TF','TR') AND o.is_ms_shipped = 0"
            : @"SELECT CAST(o.object_id AS bigint) AS object_id, o.modify_date AS modify_date
FROM sys.objects AS o
WHERE o.type IN ('V','P','FN','IF','TF','TR') AND o.is_ms_shipped = 0";

        var ddlTriggers = withDetail
            ? $@"SELECT CAST(t.object_id AS bigint) AS object_id, N'' AS [schema], t.name AS name, CAST({Inv((int)CodeKind.Trigger)} AS tinyint) AS kind,
       CAST(NULL AS nvarchar(258)) AS parent, t.modify_date AS modify_date, m.definition AS definition
FROM sys.triggers AS t
JOIN sys.sql_modules AS m ON m.object_id = t.object_id
WHERE t.parent_class = 0"
            // Joined like Modules: a CLR DDL trigger (type TA) has no sql_modules row, and listed here
            // alone it would look new on every refresh.
            : @"SELECT CAST(t.object_id AS bigint) AS object_id, t.modify_date AS modify_date
FROM sys.triggers AS t
JOIN sys.sql_modules AS m ON m.object_id = t.object_id
WHERE t.parent_class = 0";

        var checkConstraints = withDetail
            ? $@"SELECT CAST(cc.object_id AS bigint) AS object_id, s.name AS [schema], cc.name AS name, CAST({Inv((int)CodeKind.CheckConstraint)} AS tinyint) AS kind,
       tbl.name AS parent, cc.modify_date AS modify_date, cc.definition AS definition
FROM sys.check_constraints AS cc
JOIN sys.objects AS tbl ON tbl.object_id = cc.parent_object_id
JOIN sys.schemas AS s ON s.schema_id = cc.schema_id"
            : @"SELECT CAST(cc.object_id AS bigint) AS object_id, cc.modify_date AS modify_date
FROM sys.check_constraints AS cc";

        var defaultConstraints = withDetail
            ? $@"SELECT CAST(dc.object_id AS bigint) AS object_id, s.name AS [schema], dc.name AS name, CAST({Inv((int)CodeKind.DefaultConstraint)} AS tinyint) AS kind,
       tbl.name + N'.' + col.name AS parent, dc.modify_date AS modify_date, dc.definition AS definition
FROM sys.default_constraints AS dc
JOIN sys.objects AS tbl ON tbl.object_id = dc.parent_object_id
JOIN sys.columns AS col ON col.object_id = dc.parent_object_id AND col.column_id = dc.parent_column_id
JOIN sys.schemas AS s ON s.schema_id = dc.schema_id"
            : @"SELECT CAST(dc.object_id AS bigint) AS object_id, dc.modify_date AS modify_date
FROM sys.default_constraints AS dc";

        // A computed column has no object_id of its own: its parent table's object_id (cast to
        // bigint first, so the multiplication cannot overflow int) times 65536 (column_id never
        // reaches that; a table allows at most 30,000 columns) plus its column_id, uniquely.
        var computedColumns = withDetail
            ? $@"SELECT CAST(tbl.object_id AS bigint) * 65536 + cc.column_id AS object_id, s.name AS [schema], cc.name AS name, CAST({Inv((int)CodeKind.ComputedColumn)} AS tinyint) AS kind,
       tbl.name AS parent, tbl.modify_date AS modify_date, cc.definition AS definition
FROM sys.computed_columns AS cc
JOIN sys.objects AS tbl ON tbl.object_id = cc.object_id
JOIN sys.schemas AS s ON s.schema_id = tbl.schema_id"
            : @"SELECT CAST(tbl.object_id AS bigint) * 65536 + cc.column_id AS object_id, tbl.modify_date AS modify_date
FROM sys.computed_columns AS cc
JOIN sys.objects AS tbl ON tbl.object_id = cc.object_id";

        return string.Join("\n\nUNION ALL\n\n", new[] { modules, ddlTriggers, checkConstraints, defaultConstraints, computedColumns });
    }

    private static string Inv(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Inv(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static IEnumerable<List<long>> Batch(IEnumerable<long> ids, int size)
    {
        var batch = new List<long>(size);
        foreach (var id in ids)
        {
            batch.Add(id);
            if (batch.Count == size)
            {
                yield return batch;
                batch = new List<long>(size);
            }
        }

        if (batch.Count > 0) yield return batch;
    }
}
