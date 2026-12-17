using System;
using System.Collections.Generic;
using System.Linq;
using Didyma.Core.Catalog;
using Didyma.Core.Completion;
using Didyma.Core.Functions;
using Didyma.Core.Parsing;

namespace Didyma.Core.Navigation;

/// <summary>What a name in the script stands for. One of Table, Column, Function or VariableType is set.</summary>
/// <param name="ColumnOf">The table or view the column belongs to.</param>
public sealed record SymbolInfo(
    TextSpan Span,
    DbObject? Table = null,
    ColumnInfo? Column = null,
    DbObject? ColumnOf = null,
    SqlFunction? Function = null,
    string? Variable = null,
    string? VariableType = null);

/// <summary>
/// Finds what the name at a position stands for, from the loaded catalog only: a table or alias,
/// a column of the query's tables, a built-in function, or a declared @variable.
/// </summary>
public static class SymbolFinder
{
    public static SymbolInfo? At(string text, int position, ICatalogSource catalog, string? database)
    {
        var sig = ScriptTokens.BatchAt(SqlTokenizer.Tokenize(text), position);
        var at = sig.FindIndex(t => t.Start <= position && position < t.End);
        if (at < 0) return null;
        var token = sig[at];
        var span = new TextSpan(token.Start, token.End);
        var call = at + 1 < sig.Count && sig[at + 1].Kind == TokenKind.OpenParen;

        if (token.Kind == TokenKind.Variable)
        {
            return DeclaredType(sig, token.Text) is { } type ? new SymbolInfo(span, Variable: token.Text, VariableType: type) : null;
        }

        // COALESCE, CONVERT, LEFT and the like are keywords too.
        if (token.Kind == TokenKind.Keyword)
        {
            return call && SqlFunctions.Find(token.Text) is { } keywordFunction ? new SymbolInfo(span, Function: keywordFunction) : null;
        }

        if (!token.IsName) return null;

        // The dotted name the token is part of: Server.Db.Schema.Name or Alias.Column.
        var first = at;
        while (first >= 2 && sig[first - 1].Kind == TokenKind.Dot && sig[first - 2].IsName) first -= 2;
        var last = at;
        while (last + 2 < sig.Count && sig[last + 1].Kind == TokenKind.Dot && sig[last + 2].IsName) last += 2;
        var parts = Enumerable.Range(0, (last - first) / 2 + 1).Select(i => sig[first + 2 * i].Name).ToList();
        var index = (at - first) / 2;

        var context = ContextAnalyzer.Analyze(text, token.Start);
        var db = context.UseDatabase ?? database;
        var tables = context.TablesInScope.Concat(context.OuterTables ?? Array.Empty<TableRef>()).ToList();
        DbObject? Resolve(TableRef t) => ScopeResolver.Resolve(t, catalog, db)?.Object;

        if (parts.Count == 2 && index == 1 && Named(tables, parts[0]) is { } owner && Resolve(owner) is { } ownerObject)
        {
            return ColumnOf(span, ownerObject, token.Name);
        }

        // An alias where it is defined, alone, or before a column: O, O.Total.
        if (index == 0 && parts.Count <= 2 && Named(tables, token.Name) is { } table && Resolve(table) is { } aliased)
        {
            return new SymbolInfo(span, Table: aliased);
        }

        if (parts.Count == 1)
        {
            foreach (var t in tables)
            {
                if (Resolve(t) is { } candidate && ColumnOf(span, candidate, token.Name) is { } column) return column;
            }

            if (SqlFunctions.Find(token.Name) is { } function && (call || function.Parameters is null)) return new SymbolInfo(span, Function: function);
        }

        // A table, view or function named by itself: Orders, Sales.Orders, Shop.Sales.Orders.
        if (at == last && !call)
        {
            string? Part(int fromRight) => parts.Count - 1 - fromRight >= 0 ? parts[parts.Count - 1 - fromRight] : null;
            var named = new TableRef(Part(3), Part(2), Part(1), token.Name, null, sig[first].Start, token.End);
            if (Resolve(named) is { } o) return new SymbolInfo(span, Table: o);
        }

        return null;
    }

    /// <summary>A table by its alias, or by its name when it has none.</summary>
    private static TableRef? Named(List<TableRef> tables, string name) =>
        tables.FirstOrDefault(t => Same(t.Alias, name)) ?? tables.FirstOrDefault(t => t.Alias is null && Same(t.Name, name));

    private static SymbolInfo? ColumnOf(TextSpan span, DbObject table, string name) =>
        table.Columns.FirstOrDefault(c => Same(c.Name, name)) is { } column ? new SymbolInfo(span, Column: column, ColumnOf: table) : null;

    /// <summary>
    /// The type written where the variable is declared: DECLARE @x INT, a parameter of a
    /// procedure or function, DECLARE @t TABLE (...). The first such place in the batch wins.
    /// </summary>
    internal static string? DeclaredType(List<Token> sig, string variable)
    {
        for (var i = 0; i < sig.Count; i++)
        {
            if (sig[i].Kind == TokenKind.Variable && Same(sig[i].Text, variable) && IsDeclaration(sig, i) && TypeAfter(sig, i + 1) is { } type)
            {
                return type;
            }
        }

        return null;
    }

    private static string? TypeAfter(List<Token> sig, int j)
    {
        if (j < sig.Count && sig[j].IsKeyword("AS")) j++;
        if (j >= sig.Count) return null;
        var type = sig[j];
        if (type.IsKeyword("TABLE") || type.IsKeyword("CURSOR")) return type.Text.ToUpperInvariant();
        if (!type.IsName || Same(type.Text, "OUTPUT") || Same(type.Text, "READONLY")) return null;

        // sys.sysname, DECIMAL(18, 2), NVARCHAR(MAX)
        var end = j;
        while (end + 2 < sig.Count && sig[end + 1].Kind == TokenKind.Dot && sig[end + 2].IsName) end += 2;
        if (end + 1 < sig.Count && sig[end + 1].Kind == TokenKind.OpenParen) end = ScriptTokens.Matching(sig, end + 1);
        return string.Concat(sig.Skip(j).Take(end - j + 1).Select(t => t.Text));
    }

    /// <summary>After DECLARE, after a comma or parenthesis of a declaration list, or first after a procedure's name.</summary>
    private static bool IsDeclaration(List<Token> sig, int i)
    {
        if (i == 0) return false;
        var previous = sig[i - 1];
        if (previous.IsKeyword("DECLARE") || previous.Kind is TokenKind.Comma or TokenKind.OpenParen) return true;
        var j = i - 1;
        while (j >= 0 && (sig[j].IsName || sig[j].Kind == TokenKind.Dot)) j--;
        return j < i - 1 && j >= 0 && (sig[j].IsKeyword("PROC") || sig[j].IsKeyword("PROCEDURE"));
    }

    private static bool Same(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
