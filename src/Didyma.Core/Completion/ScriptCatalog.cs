using System;
using System.Collections.Generic;
using System.Linq;
using Didyma.Core.Catalog;
using Didyma.Core.Parsing;

namespace Didyma.Core.Completion;

/// <summary>
/// The tables the script declares above the caret (#temp tables, table variables, CTEs, tables it
/// creates) as a catalog the scope resolver checks before the server's, and its @variables.
/// Columns of SELECT INTO and of CTEs are read from their select lists against both catalogs.
/// </summary>
public sealed class ScriptCatalog
{
    private const string Name = "(script)";
    private readonly Dictionary<string, DeclaredKind> _kinds;

    private ScriptCatalog(DatabaseCatalog database, IReadOnlyList<DeclaredVariable> variables, Dictionary<string, DeclaredKind> kinds)
    {
        Database = database;
        Variables = variables;
        _kinds = kinds;
    }

    public DatabaseCatalog Database { get; }

    /// <summary>The batch's variables and parameters, each name once (the last declaration).</summary>
    public IReadOnlyList<DeclaredVariable> Variables { get; }

    public DeclaredKind KindOf(DbObject table) => _kinds.TryGetValue(table.Name, out var kind) ? kind : DeclaredKind.Table;

    public static ScriptCatalog Build(string text, int caret, ICatalogSource catalog, string? currentDb)
    {
        var (tables, variables) = ScriptDeclarations.Find(text, caret);
        var objects = new List<DbObject>();
        var kinds = new Dictionary<string, DeclaredKind>(StringComparer.OrdinalIgnoreCase);
        foreach (var table in tables)
        {
            // Each table may read the ones declared before it: SELECT ... INTO #b FROM #a.
            var columns = table.Columns ?? Derive(table, new DatabaseCatalog(Name, objects.ToList(), Array.Empty<ForeignKey>()), catalog, currentDb);
            objects.RemoveAll(o => string.Equals(o.Name, table.Name, StringComparison.OrdinalIgnoreCase));
            objects.Add(new DbObject(table.Schema ?? "", table.Name, ObjectKind.Table, columns));
            kinds[table.Name] = table.Kind;
        }

        var unique = variables.GroupBy(v => v.Name, StringComparer.OrdinalIgnoreCase).Select(g => g.Last()).ToList();
        return new ScriptCatalog(new DatabaseCatalog(Name, objects, Array.Empty<ForeignKey>()), unique, kinds);
    }

    private static IReadOnlyList<ColumnInfo> Derive(DeclaredTable table, DatabaseCatalog script, ICatalogSource catalog, string? currentDb)
    {
        var columns = new List<ColumnInfo>();
        if (table.Select is { } select)
        {
            var from = ScopeResolver.Resolve(select.From, catalog, currentDb, script);
            IEnumerable<ResolvedTable> Qualified(string? qualifier) => from.Where(f => qualifier is null || Eq(f.Qualifier, qualifier) || Eq(f.Object.Name, qualifier));
            foreach (var item in select.Items)
            {
                if (item.Star)
                {
                    columns.AddRange(Qualified(item.Qualifier).SelectMany(f => f.Object.Columns).Select(c => c with { PrimaryKey = false }));
                    continue;
                }

                var name = item.Alias ?? item.Column;
                if (name is null) continue;
                var source = item.Column is null ? null : Qualified(item.Qualifier).SelectMany(f => f.Object.Columns).FirstOrDefault(c => Eq(c.Name, item.Column));
                columns.Add(source is null ? new ColumnInfo(name, "", true, false, false) : source with { Name = name, PrimaryKey = false });
            }
        }

        // WITH x (a, b) AS (...): the list names the columns in order.
        if (table.ColumnNames is { } names)
        {
            columns = names.Select((n, i) => i < columns.Count ? columns[i] with { Name = n } : new ColumnInfo(n, "", true, false, false)).ToList();
        }

        return columns;
    }

    private static bool Eq(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
