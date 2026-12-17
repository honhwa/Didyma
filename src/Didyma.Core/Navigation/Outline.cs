using System;
using System.Collections.Generic;
using System.Linq;
using Didyma.Core.Parsing;

namespace Didyma.Core.Navigation;

/// <param name="Label">What the line says: "CREATE PROCEDURE dbo.Refresh", "UPDATE dbo.Orders", a region's name.</param>
/// <param name="Start">Where the caret goes when the item is picked.</param>
public sealed record OutlineItem(string Label, bool IsRegion, int Start, int End, IReadOnlyList<OutlineItem> Children);

/// <summary>A script as a tree: its --regions, its statements and what blocks and modules hold, each named by what it does.</summary>
public static class Outline
{
    public static IReadOnlyList<OutlineItem> Build(string text)
    {
        var tokens = SqlTokenizer.Tokenize(text).Where(t => !t.IsTrivia).ToList();
        var statements = StatementSplitter.Split(text).Select(s => Item(tokens, s)).ToList();
        // Regions, innermost first, take in the items that lie inside them.
        foreach (var region in NamedRegions.Find(text).OrderBy(r => r.End - r.Start))
        {
            statements = Nest(statements, region);
        }

        return statements;
    }

    private static List<OutlineItem> Nest(List<OutlineItem> items, NamedRegion region)
    {
        var inside = items.Where(i => i.Start >= region.Start && i.End <= region.End).ToList();
        var straddling = items.FirstOrDefault(i => i.Start < region.Start && i.End > region.End);
        if (straddling is not null)
        {
            // The region sits inside a block: nest it there.
            var index = items.IndexOf(straddling);
            items[index] = straddling with { Children = Nest(straddling.Children.ToList(), region) };
            return items;
        }

        var name = region.Name.Length == 0 ? "region" : region.Name;
        var node = new OutlineItem(name, true, region.Start, region.End, inside);
        var result = items.Except(inside).ToList();
        var at = result.FindIndex(i => i.Start > region.Start);
        result.Insert(at < 0 ? result.Count : at, node);
        return result;
    }

    private static OutlineItem Item(List<Token> tokens, SqlStatement statement) =>
        new(Label(tokens.Where(t => t.Start >= statement.Start && t.End <= statement.End).ToList()), false, statement.Start, statement.End,
            statement.Children.Select(c => Item(tokens, c)).ToList());

    private static readonly HashSet<string> Kinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "TABLE", "VIEW", "PROC", "PROCEDURE", "FUNCTION", "TRIGGER", "SYNONYM", "SCHEMA", "TYPE", "SEQUENCE", "INDEX", "DATABASE",
    };

    /// <summary>The statement's verb and its object: "SELECT … FROM dbo.Orders", "DECLARE @Total", "IF".</summary>
    private static string Label(List<Token> t)
    {
        if (t.Count == 0) return "";
        var verb = t[0].Text.ToUpperInvariant();
        switch (verb)
        {
            case "CREATE" or "ALTER" or "DROP":
                var i = 1;
                if (i + 1 < t.Count && Is(t[i], "OR") && Is(t[i + 1], "ALTER")) { verb += " OR ALTER"; i += 2; }
                while (i < t.Count && (Is(t[i], "UNIQUE") || Is(t[i], "CLUSTERED") || Is(t[i], "NONCLUSTERED"))) i++;
                if (i < t.Count && Kinds.Contains(t[i].Text))
                {
                    var kind = t[i].Text.ToUpperInvariant() == "PROC" ? "PROCEDURE" : t[i].Text.ToUpperInvariant();
                    if (i + 2 < t.Count && Is(t[i + 1], "IF") && Is(t[i + 2], "EXISTS")) i += 2;
                    return $"{verb} {kind} {Name(t, i + 1)}".TrimEnd();
                }
                return verb;
            case "SELECT":
                var from = t.FindIndex(x => x.IsKeyword("FROM"));
                var into = t.FindIndex(x => x.IsKeyword("INTO"));
                return into > 0 && (from < 0 || into < from) ? $"SELECT INTO {Name(t, into + 1)}"
                    : from > 0 ? $"SELECT … FROM {Name(t, from + 1)}" : "SELECT";
            case "INSERT" or "MERGE":
                return $"{verb} {Name(t, t.Count > 1 && Is(t[1], "INTO") ? 2 : 1)}".TrimEnd();
            case "UPDATE":
                return $"UPDATE {Name(t, 1)}".TrimEnd();
            case "DELETE":
                return $"DELETE {Name(t, t.Count > 1 && Is(t[1], "FROM") ? 2 : 1)}".TrimEnd();
            case "TRUNCATE":
                return $"TRUNCATE {Name(t, t.Count > 1 && Is(t[1], "TABLE") ? 2 : 1)}".TrimEnd();
            case "EXEC" or "EXECUTE":
                return $"EXEC {Name(t, 1)}".TrimEnd();
            case "DECLARE":
                return "DECLARE " + string.Join(", ", t.Where(x => x.Kind == TokenKind.Variable).Take(3).Select(x => x.Text));
            case "WITH":
                var main = t.FindLastIndex(x => x.IsKeyword("SELECT") || x.IsKeyword("INSERT") || x.IsKeyword("UPDATE") || x.IsKeyword("DELETE") || x.IsKeyword("MERGE"));
                return main > 0 ? $"WITH {Name(t, 1)} … {Label(t.Skip(main).ToList())}" : $"WITH {Name(t, 1)}".TrimEnd();
            case "BEGIN":
                return t.Count > 1 && (Is(t[1], "TRY") || Is(t[1], "CATCH") || Is(t[1], "TRAN") || Is(t[1], "TRANSACTION")) ? $"BEGIN {t[1].Text.ToUpperInvariant()}" : "BEGIN … END";
            default:
                return verb;
        }
    }

    /// <summary>A possibly dotted name from token <paramref name="i"/>: dbo.Orders, [Sales].[Order Lines], #Work, @Rows.</summary>
    private static string Name(List<Token> t, int i)
    {
        var parts = new List<string>();
        while (i < t.Count && (t[i].IsName || t[i].Kind == TokenKind.Variable))
        {
            parts.Add(t[i].Text);
            if (i + 1 >= t.Count || t[i + 1].Kind != TokenKind.Dot) break;
            i += 2;
        }

        return string.Join(".", parts);
    }

    private static bool Is(Token token, string word) => string.Equals(token.Text, word, StringComparison.OrdinalIgnoreCase);
}
