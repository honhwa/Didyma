using System;
using System.Collections.Generic;
using System.Linq;
using Didyma.Core.Catalog;

namespace Didyma.Core.Parsing;

public enum DeclaredKind
{
    /// <summary>#name or ##name: from CREATE TABLE or SELECT ... INTO.</summary>
    TempTable,

    /// <summary>DECLARE @name TABLE (...).</summary>
    TableVariable,

    /// <summary>WITH name AS (SELECT ...).</summary>
    Cte,

    /// <summary>CREATE TABLE of an ordinary table, in the script.</summary>
    Table,
}

/// <summary>One item of a select list: a column (with its qualifier), an expression with an alias, or a star.</summary>
public sealed record SelectItem(string? Qualifier, string? Column, string? Alias, bool Star);

/// <summary>A select list and the tables of its FROM, to work out the columns it produces.</summary>
public sealed record SelectList(IReadOnlyList<SelectItem> Items, IReadOnlyList<TableRef> From);

/// <summary>
/// A table the script itself declares. Its columns are written out (CREATE TABLE, DECLARE TABLE, a
/// CTE's column list) or come from a select list (SELECT INTO, a CTE without a list), which the
/// completion engine reads against the catalog.
/// </summary>
public sealed record DeclaredTable(DeclaredKind Kind, string? Schema, string Name, IReadOnlyList<ColumnInfo>? Columns, IReadOnlyList<string>? ColumnNames, SelectList? Select, int Position = -1);

/// <summary>An @variable or parameter and its declared type.</summary>
public sealed record DeclaredVariable(string Name, string Type, int Position = -1);

/// <summary>
/// What a script declares above the caret: temp tables and tables it creates (the whole script,
/// as they outlive batches within the session), and table variables, CTEs, variables and
/// procedure parameters (the caret's batch only).
/// </summary>
public static class ScriptDeclarations
{
    private static readonly HashSet<string> ColumnOptionWords = new(StringComparer.OrdinalIgnoreCase)
        { "NULL", "NOT", "IDENTITY", "PRIMARY", "DEFAULT", "CONSTRAINT", "UNIQUE", "CHECK", "COLLATE", "REFERENCES", "FOREIGN",
          "ROWGUIDCOL", "SPARSE", "MASKED", "ENCRYPTED", "GENERATED", "INDEX", "CLUSTERED", "NONCLUSTERED", "PERSISTED" };

    private static readonly HashSet<string> TableConstraintWords = new(StringComparer.OrdinalIgnoreCase)
        { "CONSTRAINT", "PRIMARY", "UNIQUE", "CHECK", "FOREIGN", "INDEX", "PERIOD" };

    private static readonly HashSet<string> SelectListEnders = new(StringComparer.OrdinalIgnoreCase)
        { "FROM", "INTO", "WHERE", "GROUP", "ORDER", "HAVING", "UNION", "EXCEPT", "INTERSECT", "OPTION", "FOR" };

    public static (IReadOnlyList<DeclaredTable> Tables, IReadOnlyList<DeclaredVariable> Variables) Find(string text, int caret)
    {
        var all = SqlTokenizer.Tokenize(text);
        var before = all.Where(t => !t.IsTrivia && t.End <= caret).ToList();
        var batch = ContextAnalyzer.BatchAround(all, caret).Where(t => !t.IsTrivia && t.End <= caret).ToList();
        var batchStart = batch.Count > 0 ? batch[0].Start : caret;

        var tables = new List<DeclaredTable>();
        var variables = new List<DeclaredVariable>();
        void AddTable(DeclaredTable table)
        {
            // A later declaration of the same name (DROP and CREATE again) replaces the earlier one.
            tables.RemoveAll(t => string.Equals(t.Name, table.Name, StringComparison.OrdinalIgnoreCase));
            tables.Add(table);
        }

        for (var i = 0; i < before.Count; i++)
        {
            var t = before[i];
            var inBatch = t.Start >= batchStart;
            if (t.IsKeyword("CREATE") && i + 1 < before.Count && before[i + 1].IsKeyword("TABLE"))
            {
                if (ReadName(before, i + 2, out var schema, out var name, out var next) && next < before.Count && before[next].Kind == TokenKind.OpenParen)
                {
                    AddTable(new DeclaredTable(name.StartsWith("#", StringComparison.Ordinal) ? DeclaredKind.TempTable : DeclaredKind.Table,
                        schema, name, ColumnDefinitions(before, next), null, null, before[i + 2].Start));
                }
            }
            else if (t.IsKeyword("SELECT"))
            {
                if (SelectInto(before, i) is { } into) AddTable(into);
            }
            else if (!inBatch)
            {
                continue;
            }
            else if (t.IsKeyword("DECLARE"))
            {
                Declare(before, i + 1, variables, AddTable);
            }
            else if ((t.IsKeyword("PROC") || t.IsKeyword("PROCEDURE") || t.IsKeyword("FUNCTION")) && i > 0 &&
                     (before[i - 1].IsKeyword("CREATE") || before[i - 1].IsKeyword("ALTER")))
            {
                Parameters(before, i + 1, variables);
            }
            else if (t.IsKeyword("WITH") && !(i + 1 < before.Count && before[i + 1].Kind == TokenKind.OpenParen))
            {
                Ctes(before, i + 1, AddTable);
            }
        }

        return (tables, variables);
    }

    /// <summary>[schema.]name at <paramref name="i"/>; next is the token after it.</summary>
    private static bool ReadName(List<Token> sig, int i, out string? schema, out string name, out int next)
    {
        schema = null;
        name = "";
        next = i;
        if (i >= sig.Count || !sig[i].IsName) return false;
        var parts = new List<string> { sig[i].Name };
        next = i + 1;
        while (next + 1 < sig.Count && sig[next].Kind == TokenKind.Dot && sig[next + 1].IsName)
        {
            parts.Add(sig[next + 1].Name);
            next += 2;
        }

        name = parts[parts.Count - 1];
        schema = parts.Count > 1 ? parts[parts.Count - 2] : null;
        return true;
    }

    /// <summary>The index of the parenthesis closing the one at <paramref name="open"/>, or the end.</summary>
    private static int Close(List<Token> sig, int open)
    {
        for (int i = open, depth = 0; i < sig.Count; i++)
        {
            if (sig[i].Kind == TokenKind.OpenParen) depth++;
            else if (sig[i].Kind == TokenKind.CloseParen && --depth == 0) return i;
        }

        return sig.Count;
    }

    /// <summary>The comma-separated items between <paramref name="from"/> and <paramref name="to"/> (exclusive), split at depth 0.</summary>
    internal static List<(int Start, int End)> Items(List<Token> sig, int from, int to)
    {
        var items = new List<(int, int)>();
        var start = from;
        for (int i = from, depth = 0; i < to; i++)
        {
            if (sig[i].Kind == TokenKind.OpenParen) depth++;
            else if (sig[i].Kind == TokenKind.CloseParen) depth--;
            else if (depth == 0 && sig[i].Kind == TokenKind.Comma)
            {
                if (i > start) items.Add((start, i));
                start = i + 1;
            }
        }

        if (to > start) items.Add((start, to));
        return items;
    }

    /// <summary>The columns of "( Id INT IDENTITY PRIMARY KEY, Name NVARCHAR(50) NOT NULL, CONSTRAINT ... )".</summary>
    private static List<ColumnInfo> ColumnDefinitions(List<Token> sig, int open)
    {
        var columns = new List<ColumnInfo>();
        foreach (var (start, end) in Items(sig, open + 1, Math.Min(Close(sig, open), sig.Count)))
        {
            var first = sig[start];
            if (!first.IsName || TableConstraintWords.Contains(first.Text)) continue;
            var typeEnd = start + 1;
            for (var depth = 0; typeEnd < end; typeEnd++)
            {
                if (sig[typeEnd].Kind == TokenKind.OpenParen) depth++;
                else if (sig[typeEnd].Kind == TokenKind.CloseParen) depth--;
                else if (depth == 0 && (ColumnOptionWords.Contains(sig[typeEnd].Text) || sig[typeEnd].IsKeyword("AS"))) break;
            }

            var words = sig.Skip(start + 1).Take(end - start - 1).Select(t => t.Text.ToUpperInvariant()).ToList();
            var type = string.Concat(sig.Skip(start + 1).Take(typeEnd - start - 1).Select(t => t.Kind == TokenKind.Comma ? ", " : t.Text)).ToUpperInvariant();
            var notNull = Enumerable.Range(0, Math.Max(0, words.Count - 1)).Any(w => words[w] == "NOT" && words[w + 1] == "NULL");
            var key = Enumerable.Range(0, Math.Max(0, words.Count - 1)).Any(w => words[w] == "PRIMARY" && words[w + 1] == "KEY");
            columns.Add(new ColumnInfo(first.Name, type, !notNull && !key, words.Contains("IDENTITY"), key, !words.Contains("AS")));
        }

        return columns;
    }

    /// <summary>"SELECT ... INTO #t FROM ...": a temp (or new) table with the select list's columns.</summary>
    private static DeclaredTable? SelectInto(List<Token> sig, int select)
    {
        var list = SelectListAt(sig, select, out var end);
        if (end >= sig.Count || !sig[end].IsKeyword("INTO") || !ReadName(sig, end + 1, out var schema, out var name, out _)) return null;
        var kind = name.StartsWith("#", StringComparison.Ordinal) ? DeclaredKind.TempTable : DeclaredKind.Table;
        return new DeclaredTable(kind, schema, name, null, null, list, sig[end + 1].Start);
    }

    /// <summary>The items of the select list starting after SELECT, and where it ends (FROM, INTO, WHERE ...).</summary>
    internal static SelectList SelectListAt(List<Token> sig, int select, out int end)
    {
        var i = select + 1;
        while (i < sig.Count && (sig[i].IsKeyword("DISTINCT") || sig[i].IsKeyword("ALL"))) i++;
        if (i < sig.Count && sig[i].IsKeyword("TOP"))
        {
            i++;
            i = i < sig.Count && sig[i].Kind == TokenKind.OpenParen ? Close(sig, i) + 1 : i + 1;
            while (i < sig.Count && (sig[i].IsKeyword("PERCENT") || sig[i].IsKeyword("WITH") || sig[i].Text.Equals("TIES", StringComparison.OrdinalIgnoreCase))) i++;
        }

        end = i;
        for (var depth = 0; end < sig.Count; end++)
        {
            var t = sig[end];
            if (t.Kind == TokenKind.OpenParen) depth++;
            else if (t.Kind == TokenKind.CloseParen && --depth < 0) break;
            else if (depth == 0 && (t.Kind == TokenKind.Semicolon || (t.Kind == TokenKind.Keyword && SelectListEnders.Contains(t.Text)))) break;
        }

        var items = Items(sig, i, end).Select(r => Item(sig, r.Start, r.End)).Where(item => item is not null).Select(item => item!).ToList();
        return new SelectList(items, ContextAnalyzer.TablesOf(sig, select));
    }

    private static SelectItem? Item(List<Token> sig, int start, int end)
    {
        var tokens = sig.Skip(start).Take(end - start).ToList();
        if (tokens.Count == 0) return null;
        if (tokens.Count == 1 && tokens[0].Text == "*") return new SelectItem(null, null, null, true);
        if (tokens.Count == 3 && tokens[0].IsName && tokens[1].Kind == TokenKind.Dot && tokens[2].Text == "*") return new SelectItem(tokens[0].Name, null, null, true);

        // Name = expression
        if (tokens.Count > 2 && tokens[0].IsName && tokens[1].Kind == TokenKind.Operator && tokens[1].Text == "=") return new SelectItem(null, null, tokens[0].Name, false);

        string? alias = null;
        var last = tokens[tokens.Count - 1];
        if (tokens.Count >= 2 && (last.IsName || last.Kind == TokenKind.String) && tokens[tokens.Count - 2].IsKeyword("AS"))
        {
            alias = last.Kind == TokenKind.String ? last.Text.Trim('\'') : last.Name;
            tokens.RemoveRange(tokens.Count - 2, 2);
        }
        else if (tokens.Count >= 2 && last.IsName && tokens[tokens.Count - 2].Kind is not (TokenKind.Dot or TokenKind.Operator))
        {
            alias = last.Name;
            tokens.RemoveAt(tokens.Count - 1);
        }

        // A plain column reference: name, or qualifier.name (or longer).
        var plain = tokens.Count % 2 == 1 && tokens.Select((t, n) => n % 2 == 0 ? t.IsName : t.Kind == TokenKind.Dot).All(ok => ok);
        if (plain)
        {
            var column = tokens[tokens.Count - 1].Name;
            var qualifier = tokens.Count >= 3 ? tokens[tokens.Count - 3].Name : null;
            return new SelectItem(qualifier, column, alias, false);
        }

        return alias is null ? null : new SelectItem(null, null, alias, false);
    }

    /// <summary>DECLARE @a INT = 1, @b NVARCHAR(50), @t TABLE (...).</summary>
    private static void Declare(List<Token> sig, int i, List<DeclaredVariable> variables, Action<DeclaredTable> addTable)
    {
        while (i < sig.Count && sig[i].Kind == TokenKind.Variable)
        {
            var name = sig[i].Text;
            var typeStart = i + 1;
            if (typeStart < sig.Count && sig[typeStart].IsKeyword("AS")) typeStart++;
            if (typeStart < sig.Count && sig[typeStart].IsKeyword("TABLE"))
            {
                variables.Add(new DeclaredVariable(name, "TABLE", sig[i].Start));
                var open = typeStart + 1;
                if (open < sig.Count && sig[open].Kind == TokenKind.OpenParen)
                {
                    addTable(new DeclaredTable(DeclaredKind.TableVariable, null, name, ColumnDefinitions(sig, open), null, null, sig[i].Start));
                    i = Close(sig, open) + 1;
                }
                else
                {
                    i = open;
                }
            }
            else
            {
                var end = typeStart;
                for (var depth = 0; end < sig.Count; end++)
                {
                    var t = sig[end];
                    if (t.Kind == TokenKind.OpenParen) depth++;
                    else if (t.Kind == TokenKind.CloseParen) depth--;
                    else if (depth == 0 && (t.Kind is TokenKind.Comma or TokenKind.Semicolon || (t.Kind == TokenKind.Operator && t.Text == "=") || (t.Kind == TokenKind.Keyword && !IsTypeWord(t)))) break;
                }

                variables.Add(new DeclaredVariable(name, TypeText(sig, typeStart, end), sig[i].Start));
                // Skip an initial value up to the next comma; a keyword that does not follow an operator
                // ("= 1 SELECT ...") starts the next statement.
                for (var depth = 0; end < sig.Count; end++)
                {
                    var t = sig[end];
                    if (t.Kind == TokenKind.OpenParen) depth++;
                    else if (t.Kind == TokenKind.CloseParen) depth--;
                    else if (depth == 0 && (t.Kind == TokenKind.Comma || t.Kind == TokenKind.Semicolon)) break;
                    else if (depth == 0 && t.Kind == TokenKind.Keyword && !t.IsKeyword("NULL") && sig[end - 1].Kind != TokenKind.Operator) break;
                }

                i = end;
            }

            if (i < sig.Count && sig[i].Kind == TokenKind.Comma) i++;
            else break;
        }
    }

    /// <summary>The parameters of CREATE PROCEDURE p @a INT, @b DATE = NULL OUTPUT AS, or of FUNCTION f(@a INT).</summary>
    private static void Parameters(List<Token> sig, int i, List<DeclaredVariable> variables)
    {
        if (!ReadName(sig, i, out _, out _, out var next)) return;
        var end = next;
        for (var depth = 0; end < sig.Count; end++)
        {
            var t = sig[end];
            if (t.Kind == TokenKind.OpenParen) depth++;
            else if (t.Kind == TokenKind.CloseParen) depth--;
            else if (depth <= 0 && (t.IsKeyword("AS") || t.IsKeyword("WITH") || t.Text.Equals("RETURNS", StringComparison.OrdinalIgnoreCase))) break;
        }

        for (var j = next; j < end; j++)
        {
            if (sig[j].Kind != TokenKind.Variable) continue;
            var typeEnd = j + 1;
            if (typeEnd < end && sig[typeEnd].IsKeyword("AS")) typeEnd++;
            var typeStart = typeEnd;
            for (var depth = 0; typeEnd < end; typeEnd++)
            {
                var t = sig[typeEnd];
                if (t.Kind == TokenKind.OpenParen) depth++;
                else if (t.Kind == TokenKind.CloseParen && --depth < 0) break;
                else if (depth == 0 && (t.Kind == TokenKind.Comma || (t.Kind == TokenKind.Operator && t.Text == "=") || (t.Kind == TokenKind.Keyword && !IsTypeWord(t)) ||
                                        t.Text.Equals("OUTPUT", StringComparison.OrdinalIgnoreCase) || t.Text.Equals("OUT", StringComparison.OrdinalIgnoreCase) ||
                                        t.Text.Equals("READONLY", StringComparison.OrdinalIgnoreCase))) break;
            }

            variables.Add(new DeclaredVariable(sig[j].Text, TypeText(sig, typeStart, typeEnd), sig[j].Start));
        }
    }

    /// <summary>WITH a (x, y) AS (SELECT ...), b AS (SELECT ...).</summary>
    private static void Ctes(List<Token> sig, int i, Action<DeclaredTable> addTable)
    {
        while (i < sig.Count && sig[i].IsName)
        {
            var name = sig[i].Name;
            var j = i + 1;
            List<string>? names = null;
            if (j < sig.Count && sig[j].Kind == TokenKind.OpenParen)
            {
                var close = Close(sig, j);
                names = sig.Skip(j + 1).Take(close - j - 1).Where(t => t.IsName).Select(t => t.Name).ToList();
                j = close + 1;
            }

            if (j + 1 >= sig.Count || !sig[j].IsKeyword("AS") || sig[j + 1].Kind != TokenKind.OpenParen) return;
            var open = j + 1;
            var body = open + 1;
            var list = body < sig.Count && sig[body].IsKeyword("SELECT") ? SelectListAt(sig, body, out _) : null;
            addTable(new DeclaredTable(DeclaredKind.Cte, null, name, null, names, list, sig[i].Start));
            i = Close(sig, open) + 1;
            if (i < sig.Count && sig[i].Kind == TokenKind.Comma) i++;
            else return;
        }
    }

    /// <summary>Words that are part of a type or a type's options rather than the next clause.</summary>
    private static bool IsTypeWord(Token t) => t.IsKeyword("VARYING") || t.IsKeyword("NATIONAL") || t.Text.Equals("MAX", StringComparison.OrdinalIgnoreCase);

    private static string TypeText(List<Token> sig, int start, int end) =>
        string.Concat(sig.Skip(start).Take(Math.Max(0, end - start)).Select(t => t.Kind == TokenKind.Comma ? ", " : t.Text)).ToUpperInvariant();
}
