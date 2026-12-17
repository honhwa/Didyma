using System;
using System.Collections.Generic;
using System.Linq;
using Didyma.Core.Catalog;

namespace Didyma.Core.Completion;

/// <summary>Finds a procedure or function by the name a script writes, and knows the system procedures everybody uses.</summary>
public static class Routines
{
    private static ParameterInfo P(string name, string type, bool output = false) => new(name, type, output);

    private static DbObject Sp(string name, params ParameterInfo[] parameters) =>
        new("sys", name, ObjectKind.Procedure, Array.Empty<ColumnInfo>(), null, parameters);

    /// <summary>The system procedures offered after EXEC, with their parameters.</summary>
    public static IReadOnlyList<DbObject> System { get; } = new[]
    {
        Sp("sp_help", P("@objname", "NVARCHAR(776)")),
        Sp("sp_helptext", P("@objname", "NVARCHAR(776)"), P("@columnname", "SYSNAME")),
        Sp("sp_helpindex", P("@objname", "NVARCHAR(776)")),
        Sp("sp_helpdb", P("@dbname", "SYSNAME")),
        Sp("sp_who", P("@loginame", "SYSNAME")),
        Sp("sp_who2", P("@loginame", "SYSNAME")),
        Sp("sp_lock", P("@spid1", "INT"), P("@spid2", "INT")),
        Sp("sp_spaceused", P("@objname", "NVARCHAR(776)"), P("@updateusage", "VARCHAR(5)")),
        Sp("sp_rename", P("@objname", "NVARCHAR(1035)"), P("@newname", "SYSNAME"), P("@objtype", "VARCHAR(13)")),
        Sp("sp_executesql", P("@stmt", "NVARCHAR(MAX)"), P("@params", "NVARCHAR(MAX)")),
        Sp("sp_configure", P("@configname", "VARCHAR(35)"), P("@configvalue", "INT")),
        Sp("sp_columns", P("@table_name", "NVARCHAR(384)"), P("@table_owner", "NVARCHAR(384)")),
        Sp("sp_tables", P("@table_name", "NVARCHAR(384)"), P("@table_owner", "NVARCHAR(384)")),
        Sp("sp_databases"),
        Sp("sp_depends", P("@objname", "NVARCHAR(776)")),
        Sp("sp_recompile", P("@objname", "NVARCHAR(776)")),
        Sp("sp_refreshview", P("@viewname", "NVARCHAR(776)")),
        Sp("sp_updatestats", P("@resample", "CHAR(8)")),
        Sp("sp_set_session_context", P("@key", "SYSNAME"), P("@value", "SQL_VARIANT"), P("@read_only", "BIT")),
        Sp("sp_readerrorlog", P("@p1", "INT"), P("@p2", "INT"), P("@p3", "NVARCHAR(4000)"), P("@p4", "NVARCHAR(4000)")),
        Sp("sp_describe_first_result_set", P("@tsql", "NVARCHAR(MAX)"), P("@params", "NVARCHAR(MAX)"), P("@browse_information_mode", "TINYINT")),
    };

    /// <summary>
    /// The routine [database.][schema.]name refers to: a system procedure, or one in the named or
    /// current database's loaded catalog. Null when unknown or not loaded yet.
    /// </summary>
    public static DbObject? Find(IReadOnlyList<string> name, ICatalogSource catalog, string? currentDb, Func<DbObject, bool>? kind = null)
    {
        if (name.Count == 0 || name.Count > 3) return null;
        var routine = name[name.Count - 1];
        var schema = name.Count >= 2 ? name[name.Count - 2] : null;
        var database = name.Count == 3 ? name[0] : currentDb;
        kind ??= o => o.IsRoutine;
        if (name.Count == 1 || string.Equals(schema, "sys", StringComparison.OrdinalIgnoreCase))
        {
            var system = System.FirstOrDefault(s => string.Equals(s.Name, routine, StringComparison.OrdinalIgnoreCase));
            if (system is not null) return system;
        }

        var db = database is null ? null : catalog.GetDatabase(database);
        var found = db?.Find(schema, routine);
        return found is not null && kind(found) ? found : null;
    }

    /// <summary>"@ProductId INT, @Name NVARCHAR(150), @Found BIT OUTPUT".</summary>
    public static string Signature(DbObject routine) =>
        string.Join(", ", (routine.Parameters ?? Array.Empty<ParameterInfo>()).Select(p => $"{p.Name} {p.Type}{(p.Output ? " OUTPUT" : "")}"));
}
