using System.Collections.Generic;
using Didyma.Core.Catalog;
using Didyma.Core.Parsing;

namespace Didyma.Core.Completion;

/// <summary>Finds the tables a batch names in the loaded catalog; unknown or not-yet-loaded ones are left out.</summary>
public static class ScopeResolver
{
    /// <param name="script">The script's own tables (#temp, table variables, CTEs, tables it creates); they win over the server's.</param>
    public static List<ResolvedTable> Resolve(IEnumerable<TableRef> tables, ICatalogSource catalog, string? currentDb, DatabaseCatalog? script = null)
    {
        var resolved = new List<ResolvedTable>();
        foreach (var t in tables)
        {
            var table = Resolve(t, catalog, currentDb, script);
            if (table is not null) resolved.Add(table);
        }

        return resolved;
    }

    public static ResolvedTable? Resolve(TableRef t, ICatalogSource catalog, string? currentDb, DatabaseCatalog? script = null)
    {
        if (script is not null && t.Server is null && t.Database is null && script.Find(t.Schema, t.Name) is { } local)
        {
            return new ResolvedTable(t.Alias ?? t.Name, local, script, null);
        }

        DatabaseCatalog? db;
        DbObject? o;
        if (t.Server is not null)
        {
            if (t.Database is null) return null;
            db = catalog.GetLinkedDatabase(t.Server, t.Database);
            o = db?.Find(t.Schema, t.Name);
            if (o is not null && o.Columns.Count == 0)
            {
                // sp_tables_ex lists no columns; they are read per table, when it is first used.
                var columns = catalog.GetLinkedColumns(t.Server, t.Database, o.Schema, o.Name);
                if (columns is not null) o = o with { Columns = columns };
            }
        }
        else
        {
            var name = t.Database ?? currentDb;
            if (name is null) return null;
            db = catalog.GetDatabase(name);
            o = db?.Find(t.Schema, t.Name);
        }

        return db is not null && o is not null ? new ResolvedTable(t.Alias ?? t.Name, o, db, t.Server) : null;
    }
}
