using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Didyma.Core.Catalog;
using Didyma.Core.Completion;
using Didyma.Core.Parsing;

namespace Didyma.Core.Navigation;

public abstract record Definition;

/// <summary>Declared in the script itself: the caret goes to <paramref name="Position"/>.</summary>
public sealed record ScriptDefinition(int Position, int Length) : Definition;

/// <summary>An object of the server: its definition is scripted into a new window.</summary>
public sealed record ServerDefinition(DbObject Object, string? Database) : Definition;

/// <summary>
/// F12: where the name at a position is defined. A variable, alias, #temp table, table variable,
/// CTE or table the script creates is found in the script; anything else in the loaded catalog.
/// </summary>
public static class Definitions
{
    public static Definition? Find(string text, int position, ICatalogSource catalog, string? database)
    {
        var all = SqlTokenizer.Tokenize(text);
        var sig = ScriptTokens.BatchAt(all, position);
        var at = sig.FindIndex(t => t.Start <= position && position <= t.End && (t.IsName || t.Kind is TokenKind.Variable));
        if (at < 0) return null;
        var token = sig[at];
        var (tables, variables) = ScriptDeclarations.Find(text, token.Start);

        if (token.Kind == TokenKind.Variable)
        {
            var declared = variables.LastOrDefault(v => string.Equals(v.Name, token.Text, StringComparison.OrdinalIgnoreCase) && v.Position >= 0);
            return declared is null ? null : new ScriptDefinition(declared.Position, declared.Name.Length);
        }

        // The dotted name the token is part of.
        var first = at;
        while (first >= 2 && sig[first - 1].Kind == TokenKind.Dot && sig[first - 2].IsName) first -= 2;
        var last = at;
        while (last + 2 < sig.Count && sig[last + 1].Kind == TokenKind.Dot && sig[last + 2].IsName) last += 2;
        var parts = Enumerable.Range(0, (last - first) / 2 + 1).Select(i => sig[first + 2 * i].Name).ToList();
        var index = (at - first) / 2;

        var context = ContextAnalyzer.Analyze(text, token.Start);
        var db = context.UseDatabase ?? database;
        var inScope = context.TablesInScope.Concat(context.OuterTables ?? Array.Empty<TableRef>()).ToList();

        // An alias (O, or the O of O.Total) goes to where the query names its table, unless the caret is on that very alias.
        if (index == 0 && inScope.FirstOrDefault(t => Eq(t.Alias, token.Name)) is { } aliased && aliased.AliasEnd != token.End)
        {
            return new ScriptDefinition(aliased.Position, aliased.End - aliased.Position);
        }

        // The alias where the query defines it: its table.
        if (index == 0 && parts.Count == 1 && inScope.FirstOrDefault(t => Eq(t.Alias, token.Name) && t.AliasEnd == token.End) is { } self)
        {
            return Table(self, tables, catalog, db);
        }

        if (index == 0 && parts.Count == 2 && inScope.FirstOrDefault(t => Eq(t.Alias, token.Name) || Eq(t.Name, token.Name)) is { } qualifierTable)
        {
            return Table(qualifierTable, tables, catalog, db);
        }

        // A column (O.Total, or Total of the query's one table) goes to its table.
        if (parts.Count == 2 && index == 1 && inScope.FirstOrDefault(t => Eq(t.Alias, parts[0]) || Eq(t.Name, parts[0])) is { } owner)
        {
            return Table(owner, tables, catalog, db);
        }

        // A table, view, procedure or function by its own name, script declarations first.
        var name = parts[parts.Count - 1];
        if (index == parts.Count - 1)
        {
            var local = tables.LastOrDefault(t => Eq(t.Name, name) && t.Position >= 0 && (parts.Count == 1 || Eq(t.Schema, parts[parts.Count - 2])));
            if (local is not null && parts.Count <= 2) return new ScriptDefinition(local.Position, local.Name.Length);
            var schema = parts.Count >= 2 ? parts[parts.Count - 2] : null;
            var database2 = parts.Count >= 3 ? parts[parts.Count - 3] : db;
            var found = database2 is null ? null : catalog.GetDatabase(database2)?.Find(schema, name);
            if (found is not null) return new ServerDefinition(found, database2);
        }

        // A bare column of the query's tables.
        if (parts.Count == 1)
        {
            foreach (var t in context.TablesInScope)
            {
                if (Table(t, tables, catalog, db) is ServerDefinition { Object: var o } server && o.Columns.Any(c => Eq(c.Name, name))) return server;
            }
        }

        return null;
    }

    private static Definition? Table(TableRef table, IReadOnlyList<DeclaredTable> declared, ICatalogSource catalog, string? database)
    {
        if (table.Server is null && table.Database is null &&
            declared.LastOrDefault(d => Eq(d.Name, table.Name) && d.Position >= 0) is { } local)
        {
            return new ScriptDefinition(local.Position, local.Name.Length);
        }

        return ScopeResolver.Resolve(table with { Alias = null }, catalog, database) is { Server: null } resolved
            ? new ServerDefinition(resolved.Object, resolved.Database.Name)
            : null;
    }

    /// <summary>A module's definition as SQL Server keeps it, turned into ALTER so running it changes the existing one.</summary>
    public static string AsAlter(string definition)
    {
        var tokens = SqlTokenizer.Tokenize(definition).Where(t => !t.IsTrivia).ToList();
        var create = tokens.FindIndex(t => t.IsKeyword("CREATE"));
        if (create < 0) return definition;
        // CREATE OR ALTER already does both.
        if (create + 2 < tokens.Count && tokens[create + 1].IsKeyword("OR") && tokens[create + 2].IsKeyword("ALTER")) return definition;
        return definition.Substring(0, tokens[create].Start) + "ALTER" + definition.Substring(tokens[create].End);
    }

    private static readonly Regex AlterHeader = new(
        @"^[ \t]*(ALTER[ \t]+(?:PROC|PROCEDURE|VIEW|FUNCTION)[ \t]+)((?:\[[^\]]+\]|\w+)(?:\.(?:\[[^\]]+\]|\w+))?)[ \t]*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// "ALTER PROCEDURE dbo.Name" alone on its line before the caret: the span Tab replaces with the
    /// module's current definition, and the last character of the name, for <see cref="Find"/>.
    /// </summary>
    public static (int Start, int Length, int Name)? AlterTarget(string text, int caret)
    {
        if (caret <= 0 || caret > text.Length) return null;
        var lineStart = text.LastIndexOf('\n', caret - 1) + 1;
        var lineEnd = text.IndexOf('\n', caret);
        if (text.Substring(caret, (lineEnd < 0 ? text.Length : lineEnd) - caret).Trim().Length != 0) return null;
        var match = AlterHeader.Match(text.Substring(lineStart, caret - lineStart));
        if (!match.Success) return null;
        var start = lineStart + match.Groups[1].Index;
        var name = match.Groups[2];
        return (start, lineStart + name.Index + name.Length - start, lineStart + name.Index + name.Length - 1);
    }

    private static bool Eq(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
