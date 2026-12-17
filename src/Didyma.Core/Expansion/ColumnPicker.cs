using System;
using System.Collections.Generic;
using System.Linq;
using Didyma.Core.Catalog;
using Didyma.Core.Completion;
using Didyma.Core.Parsing;

namespace Didyma.Core.Expansion;

/// <summary>
/// What a column picker offers at a position and the text it writes there: the columns of the
/// query the position is in (the script's #temp tables, table variables and CTEs included), the
/// same in SELECT, WHERE, GROUP BY and ORDER BY; inside INSERT's column list, only the target's
/// insertable columns. Reads only what the catalog has loaded, so it never waits for the server.
/// </summary>
public sealed class ColumnPicker
{
    private readonly string _text;
    private readonly int _position;
    private readonly bool _qualifyColumns;

    private ColumnPicker(string text, int position, IReadOnlyList<ResolvedTable> tables, bool loading, bool insertList, bool qualifyColumns)
    {
        _text = text;
        _position = position;
        _qualifyColumns = qualifyColumns;
        Tables = tables;
        Loading = loading;
        InsertList = insertList;
    }

    /// <summary>The query's tables in the order it names them, each with the columns that may be picked.</summary>
    public IReadOnlyList<ResolvedTable> Tables { get; }

    /// <summary>A table of the query is still being read from the server; asking again later finds it.</summary>
    public bool Loading { get; }

    /// <summary>The position is in INSERT's column list, where names are never qualified.</summary>
    public bool InsertList { get; }

    /// <param name="qualifyColumns">Write a lone table's alias before its columns (with several tables it is always written).</param>
    public static ColumnPicker At(string text, int position, ICatalogSource catalog, string? windowDatabase, bool qualifyColumns)
    {
        var context = ContextAnalyzer.Analyze(text, position);
        var db = context.UseDatabase ?? windowDatabase;
        var script = ScriptCatalog.Build(text, position, catalog, db).Database;
        var target = InsertTarget(text, position, context);
        var tables = new List<ResolvedTable>();
        var loading = false;
        foreach (var written in target is null ? context.TablesInScope : new[] { target })
        {
            var table = ScopeResolver.Resolve(written, catalog, db, script);
            if (table is null)
            {
                loading |= Pending(written, catalog, db);
                continue;
            }

            // A linked server's columns are read per table, on first use.
            loading |= table.Server is not null && table.Object.Columns.Count == 0;
            if (target is not null)
            {
                table = table with { Object = table.Object with { Columns = table.Object.Columns.Where(c => c.Insertable).ToList() } };
            }

            tables.Add(table);
        }

        return new ColumnPicker(text, position, tables, loading, target is not null, qualifyColumns);
    }

    /// <summary>The column as the query writes it: with its table's alias when several tables are in play, or the table has one and aliases are wanted.</summary>
    public string Reference(ResolvedTable table, ColumnInfo column)
    {
        var qualify = !InsertList && (Tables.Count > 1 || (_qualifyColumns && !string.Equals(table.Qualifier, table.Object.Name, StringComparison.OrdinalIgnoreCase)));
        return (qualify ? SqlIdentifier.Quote(table.Qualifier) + "." : "") + SqlIdentifier.Quote(column.Name);
    }

    /// <summary>The picked columns in pick order, laid out as Tab writes a star's columns.</summary>
    public string Write(IEnumerable<(ResolvedTable Table, ColumnInfo Column)> picked) =>
        TabExpander.ColumnList(_text, _position, picked.Select(p => Reference(p.Table, p.Column)).ToList());

    /// <summary>"INSERT [INTO] t (a, |": t, when the position is inside the parentheses right after the INSERT's target.</summary>
    private static TableRef? InsertTarget(string text, int position, CaretContext context)
    {
        if (context.Statement != "INSERT") return null;
        var sig = SqlTokenizer.Tokenize(text).Where(t => !t.IsTrivia && t.End <= position).ToList();
        for (int i = sig.Count - 1, depth = 0; i > 0; i--)
        {
            if (sig[i].Kind == TokenKind.CloseParen) depth++;
            else if (sig[i].Kind == TokenKind.OpenParen && depth-- == 0) return context.TablesInScope.FirstOrDefault(t => t.End == sig[i - 1].End);
        }

        return null;
    }

    /// <summary>The catalog answers null for what it has not loaded yet; a name its loaded list lacks never will be.</summary>
    private static bool Pending(TableRef table, ICatalogSource catalog, string? currentDb)
    {
        static bool Listed(IReadOnlyList<string>? names, string name) => names is null || names.Contains(name, StringComparer.OrdinalIgnoreCase);
        if (table.Server is not null)
        {
            return table.Database is not null && catalog.GetLinkedDatabase(table.Server, table.Database) is null && Listed(catalog.LinkedServers, table.Server);
        }

        var name = table.Database ?? currentDb;
        return name is not null && catalog.GetDatabase(name) is null && Listed(catalog.Databases, name);
    }
}
