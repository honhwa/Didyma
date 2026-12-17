using System;
using System.Collections.Generic;
using System.Linq;
using Didyma.Core.Navigation;
using Didyma.Core.Parsing;

namespace Didyma.Core.Refactoring;

/// <param name="Name">The name at the caret as written: an alias, or a variable with its @.</param>
/// <param name="Spans">Every place to rewrite, the one at the caret included.</param>
public sealed record RenameTarget(string Name, bool IsVariable, IReadOnlyList<TextSpan> Spans);

/// <summary>
/// Finds what renaming the name at the caret rewrites: a table alias where it is defined and
/// wherever its query uses it ("O.Total", "UPDATE O"), or an @variable throughout its batch.
/// </summary>
public static class Renamer
{
    /// <summary>Keywords after which "X.Y" names a table (schema.table), not an alias and its column.</summary>
    private static readonly HashSet<string> TableIntroducers = new(StringComparer.OrdinalIgnoreCase)
        { "FROM", "JOIN", "APPLY", "USING", "MERGE", "INTO", "UPDATE", "DELETE", "TABLE", "EXEC", "EXECUTE" };

    /// <summary>Keywords that end a FROM list, so a comma after them no longer introduces a table.</summary>
    private static readonly HashSet<string> FromEnders = new(StringComparer.OrdinalIgnoreCase)
        { "WHERE", "GROUP", "ORDER", "HAVING", "UNION", "EXCEPT", "INTERSECT", "SELECT", "SET", "OPTION", "VALUES" };

    public static RenameTarget? At(string text, int caret)
    {
        var batch = ScriptTokens.BatchAt(SqlTokenizer.Tokenize(text), caret);
        var at = ScriptTokens.NameAt(batch, caret);
        if (at < 0) return null;
        var token = batch[at];
        if (token.Kind == TokenKind.Variable)
        {
            if (token.Text.StartsWith("@@", StringComparison.Ordinal)) return null; // @@ROWCOUNT and the like
            var spans = batch.Where(t => t.Kind == TokenKind.Variable && Same(t.Text, token.Text)).Select(t => new TextSpan(t.Start, t.End)).ToList();
            return new RenameTarget(token.Text, true, spans);
        }

        return Alias(text, batch, token);
    }

    private static RenameTarget? Alias(string text, List<Token> batch, Token token)
    {
        // The statement's own tokens: a nested statement (a block's body) is not part of its query.
        var statement = StatementSplitter.At(text, token.Start);
        if (statement is null) return null;
        var sig = batch.Where(t => t.Start >= statement.Start && t.End <= statement.End &&
                                   !statement.Children.Any(c => c.Start <= t.Start && t.End <= c.End)).ToList();
        var at = sig.FindIndex(t => t.Start == token.Start);
        if (at < 0) return null;

        var definitions = Definitions(sig).Where(i => Same(sig[i].Name, token.Name)).ToList();
        var uses = Enumerable.Range(0, sig.Count).Where(i => Same(sig[i].Name, token.Name) && IsUse(sig, i)).ToList();
        var target = definitions.Contains(at) ? at : uses.Contains(at) ? Owner(sig, definitions, at) : -1;
        if (target < 0) return null;

        var spans = uses.Where(i => Owner(sig, definitions, i) == target).Append(target).Distinct().OrderBy(i => i)
            .Select(i => new TextSpan(sig[i].Start, sig[i].End)).ToList();
        return new RenameTarget(token.Name, false, spans);
    }

    /// <summary>The aliases defined in the statement: FROM, JOIN, APPLY, USING, MERGE [INTO] or a FROM-list comma, then a table or (subquery), then [AS] alias.</summary>
    private static List<int> Definitions(List<Token> sig)
    {
        var definitions = new List<int>();
        var inFrom = false;
        var outer = new Stack<bool>();
        for (var i = 0; i < sig.Count; i++)
        {
            var t = sig[i];
            if (t.Kind == TokenKind.OpenParen)
            {
                outer.Push(inFrom);
                inFrom = false;
                continue;
            }

            if (t.Kind == TokenKind.CloseParen)
            {
                inFrom = outer.Count > 0 && outer.Pop();
                continue;
            }

            if (t.IsKeyword("FROM")) inFrom = true;
            else if (t.Kind == TokenKind.Keyword && FromEnders.Contains(t.Text)) inFrom = false;
            var introduces = t.IsKeyword("FROM") || t.IsKeyword("JOIN") || t.IsKeyword("APPLY") || t.IsKeyword("USING") || t.IsKeyword("MERGE") ||
                             (t.IsKeyword("INTO") && i > 0 && sig[i - 1].IsKeyword("MERGE")) || (t.Kind == TokenKind.Comma && inFrom);
            if (introduces && AliasAfter(sig, i + 1) is var alias && alias >= 0) definitions.Add(alias);
        }

        return definitions;
    }

    /// <summary>The alias after a table source starting at <paramref name="j"/>, or -1.</summary>
    private static int AliasAfter(List<Token> sig, int j)
    {
        if (j >= sig.Count) return -1;
        if (sig[j].Kind == TokenKind.OpenParen)
        {
            j = ScriptTokens.Matching(sig, j) + 1; // (subquery) or (VALUES ...)
        }
        else if (sig[j].IsName || sig[j].Kind == TokenKind.Variable || (sig[j].Kind == TokenKind.Keyword && j + 1 < sig.Count && sig[j + 1].Kind == TokenKind.OpenParen))
        {
            j++;
            while (j < sig.Count && sig[j].Kind == TokenKind.Dot) j += j + 1 < sig.Count && sig[j + 1].IsName ? 2 : 1;
            if (j < sig.Count && sig[j].Kind == TokenKind.OpenParen) j = ScriptTokens.Matching(sig, j) + 1; // a table-valued function's arguments
        }
        else
        {
            return -1;
        }

        if (j < sig.Count && sig[j].IsKeyword("AS")) j++;
        return j < sig.Count && sig[j].IsName ? j : -1;
    }

    /// <summary>"O.Total", "O.*", or the target of "UPDATE O" / "DELETE O"; not "Sales.Orders" after FROM.</summary>
    private static bool IsUse(List<Token> sig, int i)
    {
        if (!sig[i].IsName || (i > 0 && sig[i - 1].Kind == TokenKind.Dot)) return false;
        var previous = i > 0 ? sig[i - 1] : null;
        var dotted = i + 2 < sig.Count && sig[i + 1].Kind == TokenKind.Dot;
        if (!dotted) return previous is not null && (previous.IsKeyword("UPDATE") || previous.IsKeyword("DELETE"));
        var member = sig[i + 2];
        return (member.IsName || member.Text == "*") &&
               !(i + 3 < sig.Count && sig[i + 3].Kind == TokenKind.Dot) &&
               !(previous is not null && previous.Kind == TokenKind.Keyword && TableIntroducers.Contains(previous.Text));
    }

    /// <summary>The definition a use refers to: the one with the narrowest scope that holds it, or -1.</summary>
    private static int Owner(List<Token> sig, List<int> definitions, int use)
    {
        var owner = -1;
        var narrowest = int.MaxValue;
        foreach (var d in definitions)
        {
            var (low, high) = Scope(sig, d);
            if (low < use && use < high && high - low < narrowest)
            {
                owner = d;
                narrowest = high - low;
            }
        }

        return owner;
    }

    /// <summary>
    /// Where an alias is visible, as exclusive token bounds: the parentheses around its query (the
    /// whole statement at the top), cut to its branch of a UNION, EXCEPT or INTERSECT.
    /// </summary>
    private static (int Low, int High) Scope(List<Token> sig, int definition)
    {
        int low = -1, high = sig.Count;
        for (int j = definition - 1, depth = 0; j >= 0; j--)
        {
            if (sig[j].Kind == TokenKind.CloseParen) depth++;
            else if (sig[j].Kind == TokenKind.OpenParen && depth-- == 0)
            {
                low = j;
                high = ScriptTokens.Matching(sig, j);
                break;
            }
        }

        for (int j = definition - 1, depth = 0; j > low; j--)
        {
            if (sig[j].Kind == TokenKind.CloseParen) depth++;
            else if (sig[j].Kind == TokenKind.OpenParen) depth--;
            else if (depth == 0 && IsSetOperator(sig[j]))
            {
                low = j;
                break;
            }
        }

        for (int j = definition + 1, depth = 0; j < high; j++)
        {
            if (sig[j].Kind == TokenKind.OpenParen) depth++;
            else if (sig[j].Kind == TokenKind.CloseParen) depth--;
            else if (depth == 0 && IsSetOperator(sig[j]))
            {
                high = j;
                break;
            }
        }

        return (low, high);
    }

    private static bool IsSetOperator(Token t) => t.IsKeyword("UNION") || t.IsKeyword("EXCEPT") || t.IsKeyword("INTERSECT");

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
