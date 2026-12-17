using System.Collections.Generic;
using System.Linq;

namespace Didyma.Core.Snippets;

/// <summary>
/// The library Didyma ships: written into the user's snippet folder, one folder per category, and
/// topped up when a new release adds more. A user's own edits are never overwritten.
/// </summary>
public static class DefaultSnippets
{
    /// <summary>Raised whenever this list changes, so an existing snippet folder receives the new ones.</summary>
    public const int Version = 3;

    /// <summary>
    /// Bodies earlier releases wrote that a later one improved; a file still holding one of them
    /// was never edited, so it takes the new body. A file the user changed is never touched.
    /// </summary>
    public static IReadOnlyDictionary<string, string> Replaced { get; } = new Dictionary<string, string>(System.StringComparer.OrdinalIgnoreCase)
    {
        ["grp"] = "SELECT $cursor$, COUNT(*) AS [Count]\nFROM \nGROUP BY \nORDER BY [Count] DESC;",
        ["dupes"] = "SELECT $cursor$, COUNT(*) AS Copies\nFROM \nGROUP BY \nHAVING COUNT(*) > 1\nORDER BY Copies DESC;",
        ["dedupe"] = "WITH Ranked AS\n(\n    SELECT *, ROW_NUMBER() OVER (PARTITION BY $cursor$ ORDER BY ) AS Rn\n    FROM \n)\nDELETE FROM Ranked WHERE Rn > 1;",
        ["topn"] = "WITH Ranked AS\n(\n    SELECT *, ROW_NUMBER() OVER (PARTITION BY $cursor$ ORDER BY  DESC) AS Rn\n    FROM \n)\nSELECT * FROM Ranked WHERE Rn <= 3;",
        ["upd"] = "UPDATE T\nSET T. = S.\nFROM $cursor$ AS T\nJOIN  AS S ON S. = T.\nWHERE ;",
        ["createtemp"] = "DROP TABLE IF EXISTS #Temp;\nCREATE TABLE #Temp\n(\n    Id INT NOT NULL$cursor$\n);",
    };

    public static IReadOnlyList<Snippet> All { get; } = Build();

    private static IReadOnlyList<Snippet> Build()
    {
        var all = new List<Snippet>();
        void Add(string category, params (string Name, string Description, string Body)[] snippets) =>
            all.AddRange(snippets.Select(s => new Snippet(s.Name, s.Description, s.Body, category)));

        Add("Query",
            ("ssf", "SELECT * FROM", "SELECT * FROM $cursor$"),
            ("stf", "SELECT TOP (100) * FROM", "SELECT TOP (100) * FROM $cursor$"),
            ("scf", "SELECT COUNT(*) FROM", "SELECT COUNT(*) FROM $cursor$"),
            ("sel", "SELECT ... FROM ... WHERE ...", "SELECT $cursor$\nFROM \nWHERE ;"),
            ("grp", "Count rows per group, largest first", "SELECT $column:Category$, COUNT(*) AS [Count]\nFROM $table:dbo.Orders$\nGROUP BY $column$\nORDER BY [Count] DESC;$cursor$"),
            ("page", "One page of rows with OFFSET / FETCH", "DECLARE @Page INT = 1, @PageSize INT = 50;\n\nSELECT *\nFROM $cursor$\nORDER BY 1\nOFFSET (@Page - 1) * @PageSize ROWS FETCH NEXT @PageSize ROWS ONLY;"),
            ("exists", "WHERE EXISTS (correlated subquery)", "WHERE EXISTS (SELECT 1 FROM $cursor$ AS X WHERE X. = )"),
            ("dupes", "Find duplicate keys", "SELECT $key:Email$, COUNT(*) AS Copies\nFROM $table:dbo.Customers$\nGROUP BY $key$\nHAVING COUNT(*) > 1\nORDER BY Copies DESC;$cursor$"),
            ("dedupe", "Delete duplicates, keeping the first of each key", "WITH Ranked AS\n(\n    SELECT *, ROW_NUMBER() OVER (PARTITION BY $key:Email$ ORDER BY $keep:Id$) AS Rn\n    FROM $table:dbo.Customers$\n)\nDELETE FROM Ranked WHERE Rn > 1;$cursor$"),
            ("topn", "Top N rows per group", "WITH Ranked AS\n(\n    SELECT *, ROW_NUMBER() OVER (PARTITION BY $group:CustomerId$ ORDER BY $order:OrderDate$ DESC) AS Rn\n    FROM $table:dbo.Orders$\n)\nSELECT * FROM Ranked WHERE Rn <= $n:3$;$cursor$"),
            ("stragg", "Join values into one string per group", "SELECT , STRING_AGG(CAST($cursor$ AS NVARCHAR(MAX)), N', ') WITHIN GROUP (ORDER BY ) AS List\nFROM \nGROUP BY ;"),
            ("pivot", "PIVOT rows into columns", "SELECT *\nFROM\n(\n    SELECT RowKey, ColumnKey, Value\n    FROM $cursor$\n) AS Source\nPIVOT (SUM(Value) FOR ColumnKey IN ([A], [B], [C])) AS P;"),
            ("unpivot", "Turn columns into rows with CROSS APPLY VALUES", "SELECT T.Id, V.Name, V.Value\nFROM $cursor$ AS T\nCROSS APPLY (VALUES (N'A', T.A), (N'B', T.B)) AS V(Name, Value);"),
            ("recursive", "Recursive CTE over a parent / child table", "WITH Tree AS\n(\n    SELECT Id, ParentId, 0 AS Level\n    FROM $cursor$\n    WHERE ParentId IS NULL\n    UNION ALL\n    SELECT C.Id, C.ParentId, T.Level + 1\n    FROM  AS C\n    JOIN Tree AS T ON C.ParentId = T.Id\n)\nSELECT * FROM Tree\nOPTION (MAXRECURSION 100);"),
            ("json", "Read a JSON array with OPENJSON", "DECLARE @Json NVARCHAR(MAX) = N'[{\"id\": 1, \"name\": \"a\"}]';\n\nSELECT *\nFROM OPENJSON(@Json)\nWITH\n(\n    Id INT '$.id',\n    Name NVARCHAR(100) '$.name'$cursor$\n);"),
            ("forjson", "Rows as JSON", "SELECT *\nFROM $cursor$\nFOR JSON PATH, INCLUDE_NULL_VALUES;"),
            ("daterange", "Whole days from @From to @To", "DECLARE @From DATE = DATEADD(DAY, -7, CAST(GETDATE() AS DATE)), @To DATE = CAST(GETDATE() AS DATE);\n\nWHERE $cursor$ >= @From AND  < DATEADD(DAY, 1, @To)"));

        Add("DML",
            ("ins", "INSERT ... VALUES", "INSERT INTO $cursor$ ()\nVALUES ();"),
            ("insel", "INSERT ... SELECT", "INSERT INTO $cursor$ ()\nSELECT \nFROM \nWHERE ;"),
            ("upd", "UPDATE with a join", "UPDATE T\nSET T.$column:Price$ = S.$column$\nFROM $target:dbo.Products$ AS T\nJOIN $source:#NewPrices$ AS S ON S.$key:ProductId$ = T.$key$\nWHERE $cursor$;"),
            ("del", "DELETE with a join", "DELETE T\nFROM $cursor$ AS T\nJOIN  AS S ON S. = T.\nWHERE ;"),
            ("delbatch", "Delete in batches to keep the log small", "DECLARE @Batch INT = 5000, @Deleted INT = 1;\nWHILE @Deleted > 0\nBEGIN\n    DELETE TOP (@Batch) FROM $cursor$\n    WHERE ;\n    SET @Deleted = @@ROWCOUNT;\nEND;"),
            ("merge", "MERGE: insert new rows, update existing ones", "MERGE INTO $cursor$ AS T\nUSING  AS S ON S.Id = T.Id\nWHEN MATCHED THEN\n    UPDATE SET T. = S.\nWHEN NOT MATCHED BY TARGET THEN\n    INSERT () VALUES ()\nOUTPUT $action, inserted.*;"),
            ("output", "INSERT that returns the new rows", "INSERT INTO $cursor$ ()\nOUTPUT inserted.*\nVALUES ();"));

        Add("DDL",
            ("ctable", "CREATE TABLE with an identity key and audit columns", "CREATE TABLE dbo.$cursor$\n(\n    Id INT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_ PRIMARY KEY,\n    Name NVARCHAR(100) NOT NULL,\n    IsActive BIT NOT NULL CONSTRAINT DF__IsActive DEFAULT (1),\n    CreatedTime DATETIME2(7) NOT NULL CONSTRAINT DF__CreatedTime DEFAULT (SYSDATETIME()),\n    ModifiedTime DATETIME2(7) NULL\n);"),
            ("addcol", "Add a column", "ALTER TABLE $cursor$ ADD  NVARCHAR(100) NULL;"),
            ("addidx", "Nonclustered index with included columns", "CREATE NONCLUSTERED INDEX IX_$cursor$\nON  ()\nINCLUDE ();"),
            ("addfk", "Foreign key", "ALTER TABLE $cursor$\nADD CONSTRAINT FK__ FOREIGN KEY () REFERENCES  ();"),
            ("cproc", "CREATE OR ALTER PROCEDURE with TRY ... CATCH", "CREATE OR ALTER PROCEDURE dbo.$cursor$\n    @Id INT\nAS\nBEGIN\n    SET NOCOUNT ON;\n    BEGIN TRY\n        SELECT @Id;\n    END TRY\n    BEGIN CATCH\n        THROW;\n    END CATCH;\nEND;"),
            ("cview", "CREATE OR ALTER VIEW", "CREATE OR ALTER VIEW dbo.$cursor$\nAS\nSELECT \nFROM ;"),
            ("cfunc", "Inline table-valued function", "CREATE OR ALTER FUNCTION dbo.$cursor$ (@Id INT)\nRETURNS TABLE\nAS\nRETURN\n(\n    SELECT \n    FROM \n    WHERE Id = @Id\n);"),
            ("dropif", "DROP TABLE IF EXISTS", "DROP TABLE IF EXISTS $cursor$;"));

        Add("Temp tables and variables",
            ("createtemp", "Drop and create a #temp table", "DROP TABLE IF EXISTS #$name:Temp$;\nCREATE TABLE #$name$\n(\n    Id INT NOT NULL$cursor$\n);"),
            ("selinto", "SELECT ... INTO a #temp table", "DROP TABLE IF EXISTS #Temp;\nSELECT *\nINTO #Temp\nFROM $cursor$;"),
            ("tempidx", "#temp table with a clustered index", "DROP TABLE IF EXISTS #Temp;\nCREATE TABLE #Temp\n(\n    Id INT NOT NULL$cursor$\n);\nCREATE CLUSTERED INDEX CX_Temp ON #Temp (Id);"),
            ("tablevar", "Declare a table variable", "DECLARE @Rows TABLE\n(\n    Id INT NOT NULL$cursor$\n);"),
            ("decl", "Declare a variable", "DECLARE @$cursor$ INT = ;"));

        Add("Transactions and errors",
            ("begtran", "Transaction with COMMIT / ROLLBACK lines", "BEGIN TRANSACTION;\n\n$cursor$\n\n-- COMMIT TRANSACTION;\n-- ROLLBACK TRANSACTION;"),
            ("trycatch", "TRY ... CATCH that rethrows", "BEGIN TRY\n    $cursor$\nEND TRY\nBEGIN CATCH\n    THROW;\nEND CATCH;"),
            ("trantry", "Transaction inside TRY ... CATCH, rolled back on error", "BEGIN TRY\n    BEGIN TRANSACTION;\n\n    $cursor$\n\n    COMMIT TRANSACTION;\nEND TRY\nBEGIN CATCH\n    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;\n    THROW;\nEND CATCH;"),
            ("errinfo", "The error details inside a CATCH block", "SELECT ERROR_NUMBER() AS Number, ERROR_SEVERITY() AS Severity, ERROR_STATE() AS State,\n       ERROR_PROCEDURE() AS [Procedure], ERROR_LINE() AS Line, ERROR_MESSAGE() AS Message;$cursor$"),
            ("throwif", "Stop with an error when a condition holds", "IF $cursor$\n    THROW 50001, N'', 1;"),
            ("xact", "SET XACT_ABORT ON for the batch", "SET XACT_ABORT ON;\n$cursor$"));

        Add("Patterns",
            ("cte", "Common table expression", "WITH Cte AS\n(\n    $cursor$\n)\nSELECT * FROM Cte;"),
            ("ifexists", "IF EXISTS ... BEGIN ... END", "IF EXISTS (SELECT 1 FROM $cursor$)\nBEGIN\n    \nEND;"),
            ("whileloop", "WHILE loop with a counter", "DECLARE @i INT = 0;\nWHILE @i < $cursor$10\nBEGIN\n    SET @i += 1;\nEND;"),
            ("rownum", "ROW_NUMBER() OVER (...)", "ROW_NUMBER() OVER (PARTITION BY $cursor$ ORDER BY )"),
            ("dynsql", "Parameterized dynamic SQL", "DECLARE @Sql NVARCHAR(MAX) = N'SELECT * FROM dbo.Table WHERE Id = @Id';\nEXEC sys.sp_executesql @Sql, N'@Id INT', @Id = $cursor$;"),
            ("cursorloop", "Loop over rows with a fast-forward cursor", "DECLARE @Id INT;\nDECLARE Rows CURSOR LOCAL FAST_FORWARD FOR\n    SELECT Id FROM $cursor$;\nOPEN Rows;\nFETCH NEXT FROM Rows INTO @Id;\nWHILE @@FETCH_STATUS = 0\nBEGIN\n    \n    FETCH NEXT FROM Rows INTO @Id;\nEND;\nCLOSE Rows;\nDEALLOCATE Rows;"),
            ("numbers", "A list of numbers from 1 to N", "SELECT TOP ($cursor$1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS N\nFROM sys.all_objects AS A\nCROSS JOIN sys.all_objects AS B;"),
            ("dates", "Every date between two dates", "DECLARE @From DATE = '2026-01-01', @To DATE = '2026-12-31';\n\nSELECT DATEADD(DAY, N.N - 1, @From) AS [Date]\nFROM (SELECT TOP (DATEDIFF(DAY, @From, @To) + 1) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS N\n      FROM sys.all_objects AS A CROSS JOIN sys.all_objects AS B) AS N;$cursor$"),
            ("wait", "Pause the batch", "WAITFOR DELAY '00:00:0$cursor$5';"));

        Add("Search the schema",
            ("findcol", "Find columns by name in this database",
                "SELECT s.name AS SchemaName, t.name AS TableName, c.name AS ColumnName\nFROM sys.columns AS c\nJOIN sys.tables AS t ON t.object_id = c.object_id\nJOIN sys.schemas AS s ON s.schema_id = t.schema_id\nWHERE c.name LIKE N'%$cursor$%'\nORDER BY s.name, t.name, c.name;"),
            ("findtable", "Find tables and views by name",
                "SELECT SCHEMA_NAME(o.schema_id) AS SchemaName, o.name, o.type_desc, o.modify_date\nFROM sys.objects AS o\nWHERE o.type IN ('U', 'V') AND o.name LIKE N'%$cursor$%'\nORDER BY o.name;"),
            ("findtext", "Find procedures, views and functions containing a text",
                "SELECT OBJECT_SCHEMA_NAME(m.object_id) AS SchemaName, OBJECT_NAME(m.object_id) AS ObjectName, o.type_desc\nFROM sys.sql_modules AS m\nJOIN sys.objects AS o ON o.object_id = m.object_id\nWHERE m.definition LIKE N'%$cursor$%'\nORDER BY SchemaName, ObjectName;"),
            ("deps", "What references an object",
                "SELECT OBJECT_SCHEMA_NAME(d.referencing_id) AS SchemaName, OBJECT_NAME(d.referencing_id) AS ReferencedBy, o.type_desc\nFROM sys.sql_expression_dependencies AS d\nJOIN sys.objects AS o ON o.object_id = d.referencing_id\nWHERE d.referenced_id = OBJECT_ID(N'$cursor$');"),
            ("columns", "Columns of a table with their types",
                "SELECT c.column_id, c.name, TYPE_NAME(c.user_type_id) AS TypeName, c.max_length, c.precision, c.scale, c.is_nullable, c.is_identity\nFROM sys.columns AS c\nWHERE c.object_id = OBJECT_ID(N'$cursor$')\nORDER BY c.column_id;"));

        Add("DBA - activity",
            ("running", "Requests running now, with their SQL text",
                "SELECT r.session_id, r.status, r.blocking_session_id, r.wait_type, r.total_elapsed_time / 1000 AS ElapsedSec,\n       DB_NAME(r.database_id) AS DatabaseName, t.text\nFROM sys.dm_exec_requests AS r\nCROSS APPLY sys.dm_exec_sql_text(r.sql_handle) AS t\nWHERE r.session_id <> @@SPID\nORDER BY r.total_elapsed_time DESC;$cursor$"),
            ("blocking", "Who blocks whom, with both statements",
                "SELECT r.session_id AS Blocked, r.blocking_session_id AS BlockedBy, r.wait_type, r.wait_time / 1000 AS WaitSec,\n       DB_NAME(r.database_id) AS DatabaseName, t.text AS BlockedSql, bt.text AS BlockerLastSql\nFROM sys.dm_exec_requests AS r\nCROSS APPLY sys.dm_exec_sql_text(r.sql_handle) AS t\nLEFT JOIN sys.dm_exec_connections AS bc ON bc.session_id = r.blocking_session_id\nOUTER APPLY sys.dm_exec_sql_text(bc.most_recent_sql_handle) AS bt\nWHERE r.blocking_session_id <> 0\nORDER BY r.wait_time DESC;$cursor$"),
            ("sessions", "Sessions per login, host and program",
                "SELECT s.login_name, s.host_name, s.program_name, COUNT(*) AS Sessions,\n       SUM(CASE WHEN s.status = 'running' THEN 1 ELSE 0 END) AS Running\nFROM sys.dm_exec_sessions AS s\nWHERE s.is_user_process = 1\nGROUP BY s.login_name, s.host_name, s.program_name\nORDER BY Sessions DESC;$cursor$"),
            ("opentran", "Open transactions and how long they have been open",
                "SELECT st.session_id, s.login_name, s.host_name, at.transaction_begin_time,\n       DATEDIFF(SECOND, at.transaction_begin_time, SYSDATETIME()) AS OpenSec, t.text AS LastSql\nFROM sys.dm_tran_session_transactions AS st\nJOIN sys.dm_tran_active_transactions AS at ON at.transaction_id = st.transaction_id\nJOIN sys.dm_exec_sessions AS s ON s.session_id = st.session_id\nJOIN sys.dm_exec_connections AS c ON c.session_id = st.session_id\nOUTER APPLY sys.dm_exec_sql_text(c.most_recent_sql_handle) AS t\nORDER BY at.transaction_begin_time;$cursor$"),
            ("waits", "Top waits since the last restart",
                "SELECT TOP (20) wait_type, wait_time_ms / 1000 AS WaitSec, waiting_tasks_count,\n       CAST(100.0 * wait_time_ms / SUM(wait_time_ms) OVER () AS DECIMAL(5, 2)) AS Pct\nFROM sys.dm_os_wait_stats\nWHERE wait_type NOT LIKE N'SLEEP%' AND wait_type NOT LIKE N'%QUEUE%' AND wait_type NOT LIKE N'XE%'\n  AND wait_type NOT IN (N'BROKER_TASK_STOP', N'CHECKPOINT_QUEUE', N'DIRTY_PAGE_POLL', N'HADR_FILESTREAM_IOMGR_IOCOMPLETION', N'SP_SERVER_DIAGNOSTICS_SLEEP', N'WAITFOR')\nORDER BY wait_time_ms DESC;$cursor$"));

        Add("DBA - performance",
            ("topcpu", "Cached queries using the most CPU",
                "SELECT TOP (20) qs.total_worker_time / 1000 AS TotalCpuMs, qs.execution_count,\n       qs.total_worker_time / qs.execution_count / 1000 AS AvgCpuMs, qs.total_logical_reads / qs.execution_count AS AvgReads,\n       DB_NAME(t.dbid) AS DatabaseName, t.text\nFROM sys.dm_exec_query_stats AS qs\nCROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) AS t\nORDER BY qs.total_worker_time DESC;$cursor$"),
            ("missingidx", "Index suggestions from the missing-index DMVs",
                "SELECT TOP (25) DB_NAME(d.database_id) AS DatabaseName, d.statement AS TableName, d.equality_columns, d.inequality_columns, d.included_columns,\n       s.user_seeks, s.avg_user_impact, CAST(s.user_seeks * s.avg_total_user_cost * s.avg_user_impact AS BIGINT) AS Score\nFROM sys.dm_db_missing_index_details AS d\nJOIN sys.dm_db_missing_index_groups AS g ON g.index_handle = d.index_handle\nJOIN sys.dm_db_missing_index_group_stats AS s ON s.group_handle = g.index_group_handle\nORDER BY Score DESC;$cursor$"),
            ("idxusage", "How indexes in this database are used",
                "SELECT OBJECT_NAME(i.object_id) AS TableName, i.name AS IndexName, i.type_desc,\n       u.user_seeks, u.user_scans, u.user_lookups, u.user_updates, u.last_user_seek\nFROM sys.indexes AS i\nLEFT JOIN sys.dm_db_index_usage_stats AS u ON u.object_id = i.object_id AND u.index_id = i.index_id AND u.database_id = DB_ID()\nWHERE OBJECTPROPERTY(i.object_id, 'IsUserTable') = 1\nORDER BY u.user_updates DESC;$cursor$"),
            ("fragment", "Index fragmentation in this database",
                "SELECT OBJECT_NAME(ps.object_id) AS TableName, i.name AS IndexName, ps.avg_fragmentation_in_percent, ps.page_count\nFROM sys.dm_db_index_physical_stats(DB_ID(), NULL, NULL, NULL, 'LIMITED') AS ps\nJOIN sys.indexes AS i ON i.object_id = ps.object_id AND i.index_id = ps.index_id\nWHERE ps.page_count > 1000\nORDER BY ps.avg_fragmentation_in_percent DESC;$cursor$"),
            ("statsage", "When statistics were last updated",
                "SELECT OBJECT_NAME(s.object_id) AS TableName, s.name AS StatsName, sp.last_updated, sp.rows, sp.modification_counter\nFROM sys.stats AS s\nCROSS APPLY sys.dm_db_stats_properties(s.object_id, s.stats_id) AS sp\nWHERE OBJECTPROPERTY(s.object_id, 'IsUserTable') = 1\nORDER BY sp.modification_counter DESC;$cursor$"),
            ("stats", "IO and time statistics for the next query", "SET STATISTICS IO, TIME ON;\n$cursor$\nSET STATISTICS IO, TIME OFF;"));

        Add("DBA - storage",
            ("tablesize", "Row counts and sizes of the tables in this database",
                "SELECT s.name AS SchemaName, t.name AS TableName,\n       SUM(CASE WHEN p.index_id IN (0, 1) THEN p.row_count END) AS [Rows],\n       SUM(p.reserved_page_count) * 8 / 1024 AS ReservedMB\nFROM sys.dm_db_partition_stats AS p\nJOIN sys.tables AS t ON t.object_id = p.object_id\nJOIN sys.schemas AS s ON s.schema_id = t.schema_id\nGROUP BY s.name, t.name\nORDER BY ReservedMB DESC;$cursor$"),
            ("dbsize", "Size and free space of every database file",
                "SELECT DB_NAME(database_id) AS DatabaseName, name AS FileName, type_desc, size * 8 / 1024 AS SizeMB, physical_name\nFROM sys.master_files\nORDER BY SizeMB DESC;$cursor$"),
            ("logspace", "Log size and use per database", "DBCC SQLPERF(LOGSPACE);$cursor$"));

        Add("DBA - jobs and backups",
            ("jobs", "SQL Agent jobs and their last outcome",
                "SELECT j.name, j.enabled, h.run_date, h.run_time, h.run_duration,\n       CASE h.run_status WHEN 0 THEN 'Failed' WHEN 1 THEN 'Succeeded' WHEN 2 THEN 'Retry' WHEN 3 THEN 'Canceled' ELSE 'Running' END AS LastOutcome\nFROM msdb.dbo.sysjobs AS j\nOUTER APPLY (SELECT TOP (1) * FROM msdb.dbo.sysjobhistory AS h WHERE h.job_id = j.job_id AND h.step_id = 0 ORDER BY h.instance_id DESC) AS h\nORDER BY j.name;$cursor$"),
            ("jobfails", "SQL Agent steps that failed in the last day",
                "SELECT j.name AS JobName, h.step_id, h.step_name, msdb.dbo.agent_datetime(h.run_date, h.run_time) AS RunAt, h.message\nFROM msdb.dbo.sysjobhistory AS h\nJOIN msdb.dbo.sysjobs AS j ON j.job_id = h.job_id\nWHERE h.run_status = 0 AND msdb.dbo.agent_datetime(h.run_date, h.run_time) > DATEADD(DAY, -1, GETDATE())\nORDER BY RunAt DESC;$cursor$"),
            ("backups", "Last full, differential and log backup per database",
                "SELECT d.name AS DatabaseName, d.recovery_model_desc,\n       MAX(CASE WHEN b.type = 'D' THEN b.backup_finish_date END) AS LastFull,\n       MAX(CASE WHEN b.type = 'I' THEN b.backup_finish_date END) AS LastDiff,\n       MAX(CASE WHEN b.type = 'L' THEN b.backup_finish_date END) AS LastLog\nFROM sys.databases AS d\nLEFT JOIN msdb.dbo.backupset AS b ON b.database_name = d.name\nGROUP BY d.name, d.recovery_model_desc\nORDER BY d.name;$cursor$"));

        return all;
    }
}
