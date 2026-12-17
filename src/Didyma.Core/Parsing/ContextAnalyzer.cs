using System;
using System.Collections.Generic;
using System.Linq;
using Didyma.Core.Functions;

namespace Didyma.Core.Parsing;

/// <summary>
/// Works out what belongs at the caret of a half-typed script: which clause it is in, the
/// multi-part name being typed, and the tables the batch names. Token based, so it works on
/// SQL that does not parse yet; it never throws.
/// </summary>
public static class ContextAnalyzer
{
    private static readonly HashSet<string> TableSourceKeywords = new(StringComparer.OrdinalIgnoreCase)
        { "FROM", "INTO", "UPDATE", "TABLE", "USING", "APPLY", "DELETE", "MERGE" };

    private static readonly HashSet<string> ColumnKeywords = new(StringComparer.OrdinalIgnoreCase)
        { "SELECT", "WHERE", "ON", "AND", "OR", "BY", "HAVING", "SET", "WHEN", "THEN", "ELSE", "CASE", "NOT",
          "DISTINCT", "RETURN", "IN", "IS", "LIKE", "BETWEEN", "PRINT", "VALUES", "ALL", "ANY", "SOME" };

    /// <summary>Keywords that start a FROM-list item: a comma after them continues the list.</summary>
    private static readonly HashSet<string> FromListKeywords = new(StringComparer.OrdinalIgnoreCase)
        { "FROM", "JOIN", "ON", "APPLY", "USING" };

    /// <summary>Keywords that start an expression list: a comma after them continues that list.</summary>
    private static readonly HashSet<string> ExpressionListKeywords = new(StringComparer.OrdinalIgnoreCase)
        { "SELECT", "BY", "SET", "VALUES", "WHERE", "HAVING", "AND", "OR", "WHEN", "THEN", "ELSE", "DISTINCT", "TOP", "RETURN", "PRINT" };

    /// <summary>Statement keywords that end a FROM list, so a later name is not read as a table.</summary>
    private static readonly HashSet<string> TableStarters = new(StringComparer.OrdinalIgnoreCase)
        { "FROM", "JOIN", "UPDATE", "INTO", "USING", "APPLY", "MERGE" };

    public static CaretContext Analyze(string text, int caret)
    {
        caret = Math.Max(0, Math.Min(caret, text.Length));
        var all = SqlTokenizer.Tokenize(text);

        var useDatabase = FindUseDatabase(all, caret);
        var literal = all.FirstOrDefault(t => t.Kind is TokenKind.String or TokenKind.Comment &&
                                              t.Start < caret && (caret < t.End || (caret == t.End && !t.IsTerminated)));
        if (literal is not null)
        {
            return (literal.Kind == TokenKind.String ? ValueString(text, all, literal, caret, useDatabase) : null)
                   ?? Empty(caret, useDatabase, insideStringOrComment: true);
        }

        var batch = BatchAround(all, caret);
        var sig = batch.Where(t => !t.IsTrivia).ToList();
        var queries = QueriesAround(sig, caret);
        // The name being typed is not yet a table of the query: its partial text would claim an alias.
        var tables = queries.Count == 0 ? new List<TableRef>() : queries[0].Tables.Where(t => !(t.Position <= caret && caret <= t.End)).ToList();
        var outer = queries.Skip(1).SelectMany(q => q.Tables).ToList();
        var statement = queries.Count == 0 ? null : queries[0].Statement;

        // The last significant token that starts before the caret.
        var k = sig.FindLastIndex(t => t.Start < caret);
        if (k < 0)
        {
            return new CaretContext(ClauseKind.None, Array.Empty<string>(), "", caret, 0, tables, useDatabase, false, false, outer, statement);
        }

        string prefix;
        int replaceStart;
        int before; // index of the token before the part being typed
        var current = sig[k];
        if ((current.IsName || current.Kind == TokenKind.Keyword) && current.End >= caret)
        {
            // Caret inside or at the end of a word: complete that word.
            var typed = current.Text.Substring(0, caret - current.Start);
            prefix = current.Kind == TokenKind.QuotedIdentifier ? Unbracket(typed) : typed;
            replaceStart = current.Start;
            before = k - 1;
        }
        else if (current.Kind == TokenKind.Variable && current.End >= caret)
        {
            // "@to|" or "@@ro|": matched without the @ signs, replaced with them.
            prefix = current.Text.Substring(0, caret - current.Start).TrimStart('@');
            replaceStart = current.Start;
            before = k - 1;
        }
        else if (current.Kind == TokenKind.Dot && current.End == caret)
        {
            prefix = "";
            replaceStart = caret;
            before = k;
        }
        else
        {
            prefix = "";
            replaceStart = caret;
            before = k;
            if (current.Kind == TokenKind.Dot)
            {
                // "dbo. |" is not a name being typed.
                return new CaretContext(ClauseKind.None, Array.Empty<string>(), "", caret, 0, tables, useDatabase, false, false, outer, statement);
            }
        }

        var qualifiers = new List<string>();
        var p = before;
        while (p >= 0 && sig[p].Kind == TokenKind.Dot)
        {
            var q = p - 1;
            if (q >= 0 && sig[q].IsName)
            {
                qualifiers.Insert(0, sig[q].Name);
                p = q - 1;
            }
            else if (q >= 0 && sig[q].Kind == TokenKind.Dot)
            {
                qualifiers.Insert(0, "");
                p = q;
            }
            else
            {
                break;
            }
        }

        var clause = Classify(sig, p);
        var call = p >= 0 ? EnclosingCall(sig, p) : null;
        if (qualifiers.Count == 0 && p >= 0 && TypeGoesAfter(sig, p, call)) clause = ClauseKind.DataType;

        // DBCC |: the DBCC commands.
        var dbcc = qualifiers.Count == 0 && p >= 0 && sig[p].IsKeyword("DBCC");
        if (dbcc) clause = ClauseKind.ValueList;

        // A clause keyword being typed ("select a from|") is not a name to complete.
        if (current.Kind == TokenKind.Keyword && current.End >= caret && qualifiers.Count == 0 &&
            clause is ClauseKind.Column or ClauseKind.None)
        {
            clause = ClauseKind.None;
        }

        // "from dbo.T AS X wh|": the table is complete, so the word is what follows it, not an alias.
        // On a line of its own it may as well start a new statement, which the statement list covers.
        if (clause == ClauseKind.None && qualifiers.Count == 0 && p >= 0 && EndsTable(sig, p, tables) &&
            text.LastIndexOf('\n', Math.Max(0, replaceStart - 1)) < sig[p].Start)
        {
            clause = ClauseKind.AfterTable;
        }

        // EXEC @status = |
        if (qualifiers.Count == 0 && p >= 2 && sig[p].Kind == TokenKind.Operator && sig[p].Text == "=" && sig[p - 1].Kind == TokenKind.Variable &&
            (sig[p - 2].IsKeyword("EXEC") || sig[p - 2].IsKeyword("EXECUTE")))
        {
            clause = ClauseKind.Procedure;
        }

        var exec = clause == ClauseKind.Procedure ? null : ExecAround(sig, k, caret, current.Kind == TokenKind.Variable && current.End >= caret ? before : -1);
        if (current.Kind == TokenKind.Variable && current.End >= caret && clause is not (ClauseKind.TableSource or ClauseKind.Join))
        {
            // A new name is being declared there, not a known one used.
            clause = DeclaresVariable(sig, p) ? ClauseKind.None : ClauseKind.Variable;
        }

        var aliasAllowed = clause == ClauseKind.Join || (clause == ClauseKind.TableSource && AliasAllowedAfter(sig, p));
        var onTable = clause == ClauseKind.Column && qualifiers.Count == 0 ? JoinedTableOfOn(sig, p, tables) : null;
        var compared = clause == ClauseKind.Column ? ComparedBefore(sig, p) : null;
        var groupBy = clause == ClauseKind.Column && qualifiers.Count == 0 && p >= 1 && sig[p].IsKeyword("BY") && sig[p - 1].IsKeyword("GROUP") &&
                      queries.Count > 0 && queries[0].Statement == "SELECT"
            ? Groupable(text, sig, queries[0].Start)
            : null;
        var values = p >= 0 && queries.Count > 0 && queries[0].Statement == "INSERT" ? ValuesRowAt(sig, p, queries[0].Start) : null;
        return new CaretContext(clause, qualifiers, prefix, replaceStart, caret - replaceStart, tables, useDatabase, false, aliasAllowed, outer, statement, onTable, compared, call, exec, groupBy, values,
            dbcc ? ValueLists.Dbcc : null);
    }

    /// <summary>
    /// SERVERPROPERTY('|') and the other property names, x AT TIME ZONE '|', OPTION (USE HINT ('|')):
    /// a string whose value comes from a fixed list, on the line its quote opens. Null for any other string.
    /// </summary>
    private static CaretContext? ValueString(string text, IReadOnlyList<Token> all, Token literal, int caret, string? useDatabase)
    {
        var start = literal.Start + (literal.Text[0] == '\'' ? 1 : 2); // after ' or N'
        // An unclosed quote runs on to the next one in the script: past its own line it is no value being typed.
        if (caret < start || text.IndexOfAny(new[] { '\r', '\n' }, start, caret - start) >= 0) return null;

        var sig = BatchAround(all, caret).Where(t => !t.IsTrivia).ToList();
        var i = sig.FindIndex(t => t.Start == literal.Start);
        string? list = null;
        if (i >= 3 && Eq(sig[i - 1].Text, "ZONE") && Eq(sig[i - 2].Text, "TIME") && Eq(sig[i - 3].Text, "AT"))
        {
            list = ValueLists.TimeZones;
        }
        else if (i >= 1 && sig[i - 1].Kind is TokenKind.OpenParen or TokenKind.Comma)
        {
            var open = OpenParenOf(sig, i - 1, out var argument);
            if (open >= 2 && Eq(sig[open - 1].Text, "HINT") && sig[open - 2].IsKeyword("USE")) list = ValueLists.UseHints;
            else if (open >= 1 && ValueLists.TakesProperty(sig[open - 1].Text, argument)) list = sig[open - 1].Text.ToUpperInvariant();
        }

        return list is null ? null
            : new CaretContext(ClauseKind.ValueList, Array.Empty<string>(), text.Substring(start, caret - start), start, caret - start,
                Array.Empty<TableRef>(), useDatabase, false, ValueList: list);
    }

    /// <summary>"INSERT INTO t (a, b) VALUES (1, |" or a later row "(…), (…, |": the target, its columns and the value index.</summary>
    private static ValuesRow? ValuesRowAt(List<Token> sig, int p, int insert)
    {
        var open = OpenParenOf(sig, p, out var argument);
        if (open < 1) return null;
        // Back over earlier rows "(...)," to VALUES.
        var i = open - 1;
        while (i >= 1 && sig[i].Kind == TokenKind.Comma && sig[i - 1].Kind == TokenKind.CloseParen)
        {
            var close = i - 1;
            for (var depth = 0; close >= 0; close--)
            {
                if (sig[close].Kind == TokenKind.CloseParen) depth++;
                else if (sig[close].Kind == TokenKind.OpenParen && --depth == 0) break;
            }

            i = close - 1;
        }

        if (i < 0 || !sig[i].IsKeyword("VALUES")) return null;
        var target = insert + 1;
        if (target < sig.Count && sig[target].IsKeyword("INTO")) target++;
        if (!TryReadTable(sig, target, out var table)) return null;

        // The column list, if the INSERT writes one: "(" right after the table name.
        var afterName = sig.FindIndex(target, t => t.Start >= table.End);
        List<string>? columns = null;
        if (afterName >= 0 && afterName < i && sig[afterName].Kind == TokenKind.OpenParen)
        {
            columns = sig.Skip(afterName + 1).TakeWhile(t => t.Kind != TokenKind.CloseParen).Where(t => t.IsName).Select(t => t.Name).ToList();
        }

        return new ValuesRow(table with { Alias = null }, columns, argument);
    }

    private static readonly HashSet<string> Aggregates = new(StringComparer.OrdinalIgnoreCase)
        { "COUNT", "COUNT_BIG", "SUM", "AVG", "MIN", "MAX", "STRING_AGG", "STDEV", "STDEVP", "VAR", "VARP", "APPROX_COUNT_DISTINCT", "GROUPING", "GROUPING_ID", "CHECKSUM_AGG" };

    /// <summary>The select list's expressions without their aliases, leaving out aggregates, window functions, constants and stars.</summary>
    private static IReadOnlyList<string> Groupable(string text, List<Token> sig, int select)
    {
        ScriptDeclarations.SelectListAt(sig, select, out var end);
        var first = select + 1;
        while (first < end && (sig[first].IsKeyword("DISTINCT") || sig[first].IsKeyword("ALL"))) first++;
        if (first < end && sig[first].IsKeyword("TOP"))
        {
            first++;
            if (first < end && sig[first].Kind == TokenKind.OpenParen)
            {
                for (var depth = 0; first < end; first++)
                {
                    if (sig[first].Kind == TokenKind.OpenParen) depth++;
                    else if (sig[first].Kind == TokenKind.CloseParen && --depth == 0) { first++; break; }
                }
            }
            else
            {
                first++;
            }
        }

        var expressions = new List<string>();
        foreach (var (start, stop) in ScriptDeclarations.Items(sig, first, end))
        {
            int s = start, e = stop;
            if (e - s >= 3 && sig[s].IsName && sig[s + 1].Kind == TokenKind.Operator && sig[s + 1].Text == "=") s += 2; // Alias = expression
            else if (e - s >= 3 && sig[e - 2].IsKeyword("AS")) e -= 2;
            else if (e - s >= 2 && sig[e - 1].IsName && sig[e - 2].Kind is not (TokenKind.Dot or TokenKind.Operator)) e -= 1;
            var tokens = sig.Skip(s).Take(e - s).ToList();
            if (tokens.Count == 0 || tokens[tokens.Count - 1].Text == "*" && (tokens.Count == 1 || tokens[tokens.Count - 2].Kind == TokenKind.Dot) || tokens.Any(t => t.IsKeyword("OVER")) ||
                tokens.Where((t, i) => i + 1 < tokens.Count && tokens[i + 1].Kind == TokenKind.OpenParen && Aggregates.Contains(t.Text)).Any() ||
                tokens.All(t => t.Kind is TokenKind.Number or TokenKind.String or TokenKind.Operator or TokenKind.OpenParen or TokenKind.CloseParen || t.IsKeyword("NULL")))
            {
                continue;
            }

            expressions.Add(text.Substring(tokens[0].Start, tokens[tokens.Count - 1].End - tokens[0].Start));
        }

        return expressions;
    }

    /// <summary>
    /// "EXEC [@status =] [db.][schema.]proc arg, |": the procedure and the argument at the caret.
    /// <paramref name="variableBefore"/> is the token before an @name being typed, or -1.
    /// </summary>
    private static ExecCall? ExecAround(List<Token> sig, int last, int caret, int variableBefore)
    {
        // Back to the EXEC that starts this statement, over arguments only.
        var exec = -1;
        for (int i = last, depth = 0; i >= 0; i--)
        {
            var t = sig[i];
            if (t.Kind == TokenKind.CloseParen) depth++;
            else if (t.Kind == TokenKind.OpenParen && --depth < 0) return null;
            else if (depth > 0) continue;
            else if (t.IsKeyword("EXEC") || t.IsKeyword("EXECUTE")) { exec = i; break; }
            else if (t.Kind == TokenKind.Semicolon || (t.Kind == TokenKind.Keyword && !(t.IsKeyword("OUTPUT") || t.IsKeyword("NULL") || t.IsKeyword("DEFAULT")))) return null;
        }

        if (exec < 0) return null;
        var n = exec + 1;
        if (n + 1 < sig.Count && sig[n].Kind == TokenKind.Variable && sig[n + 1].Kind == TokenKind.Operator && sig[n + 1].Text == "=") n += 2;
        if (n >= sig.Count || !sig[n].IsName) return null;
        var name = new List<string> { sig[n].Name };
        var end = n;
        while (end + 2 < sig.Count && sig[end + 1].Kind == TokenKind.Dot && sig[end + 2].IsName)
        {
            name.Add(sig[end + 2].Name);
            end += 2;
        }

        // The caret must be past the name, with a space or an argument in between.
        if (sig[end].End >= caret) return null;
        var commas = 0;
        for (int i = end + 1, depth = 0; i < sig.Count && sig[i].Start < caret; i++)
        {
            if (sig[i].Kind == TokenKind.OpenParen) depth++;
            else if (sig[i].Kind == TokenKind.CloseParen) depth--;
            else if (depth == 0 && sig[i].Kind == TokenKind.Comma) commas++;
        }

        var naming = variableBefore >= 0 && (variableBefore == end || sig[variableBefore].Kind == TokenKind.Comma);
        return new ExecCall(name, commas, naming, sig[end].End);
    }

    /// <summary>The innermost unclosed parenthesis at or before <c>sig[index]</c> (-1 if none), and how many commas follow it at its level.</summary>
    private static int OpenParenOf(List<Token> sig, int index, out int commas)
    {
        commas = 0;
        for (int i = index, depth = 0; i >= 0; i--)
        {
            var t = sig[i];
            if (t.Kind == TokenKind.CloseParen) depth++;
            else if (t.Kind == TokenKind.OpenParen && depth-- == 0) return i;
            else if (depth == 0 && t.Kind == TokenKind.Comma) commas++;
            else if (depth == 0 && t.Kind == TokenKind.Semicolon) return -1;
        }

        return -1;
    }

    /// <summary>The call whose parentheses hold <c>sig[index]</c>, when a name or keyword comes before the parenthesis.</summary>
    private static FunctionCall? EnclosingCall(List<Token> sig, int index)
    {
        var open = OpenParenOf(sig, index, out var commas);
        var name = open > 0 ? sig[open - 1] : null;
        return name is not null && (name.IsName || name.Kind == TokenKind.Keyword) ? new FunctionCall(name.Name, commas, name.Start) : null;
    }

    /// <summary>CAST(x AS |, CONVERT(|, DECLARE @x |, DECLARE @x AS |, and a column name in CREATE TABLE t (... or DECLARE @t TABLE (...).</summary>
    private static bool TypeGoesAfter(List<Token> sig, int p, FunctionCall? call)
    {
        var t = sig[p];
        var previous = p > 0 ? sig[p - 1] : null;
        if (t.Kind == TokenKind.Variable && previous is not null && previous.IsKeyword("DECLARE")) return true;
        if (t.IsKeyword("AS"))
        {
            if (previous?.Kind == TokenKind.Variable && p > 1 && sig[p - 2].IsKeyword("DECLARE")) return true;
            if (call is not null && (Eq(call.Name, "CAST") || Eq(call.Name, "TRY_CAST"))) return true;
        }

        if (t.Kind == TokenKind.OpenParen && call is not null && call.Argument == 0 && (Eq(call.Name, "CONVERT") || Eq(call.Name, "TRY_CONVERT"))) return true;

        // "(Id |" or ", Name |" in the column list of a table being defined: TABLE ( or TABLE name (.
        if (!t.IsName || previous is null || previous.Kind is not (TokenKind.OpenParen or TokenKind.Comma)) return false;
        var open = OpenParenOf(sig, p, out _);
        var j = open - 1;
        while (j >= 0 && (sig[j].IsName || sig[j].Kind == TokenKind.Dot)) j--;
        return open > 0 && j >= 0 && sig[j].IsKeyword("TABLE");
    }
    private static bool Eq(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>After DECLARE, a comma of a DECLARE list, or in a procedure or function header before its AS.</summary>
    private static bool DeclaresVariable(List<Token> sig, int p)
    {
        if (p < 0) return false;
        if (sig[p].IsKeyword("DECLARE")) return true;
        for (int i = p, depth = 0; i >= 0; i--)
        {
            var t = sig[i];
            if (t.Kind == TokenKind.CloseParen) depth++;
            else if (t.Kind == TokenKind.OpenParen) depth = Math.Max(0, depth - 1); // a function header's own parenthesis
            else if (t.Kind == TokenKind.Semicolon && depth == 0) return false;
            else if (depth > 0 || t.Kind != TokenKind.Keyword) continue;
            else if (t.IsKeyword("DECLARE")) return sig[p].Kind == TokenKind.Comma;
            else if (t.IsKeyword("AS") || QueryStarters.Contains(t.Text) || t.IsKeyword("SET") || t.IsKeyword("EXEC") || t.IsKeyword("EXECUTE")) return false;
            else if ((t.IsKeyword("PROC") || t.IsKeyword("PROCEDURE") || t.IsKeyword("FUNCTION")) && i > 0 &&
                     (sig[i - 1].IsKeyword("CREATE") || sig[i - 1].IsKeyword("ALTER") || sig[i - 1].IsKeyword("OR"))) return true;
        }

        return false;
    }

    /// <summary>"JOIN t ON |" or "JOIN t ON a = b AND |": the table the ON belongs to, the last one written before it.</summary>
    private static TableRef? JoinedTableOfOn(List<Token> sig, int index, List<TableRef> tables)
    {
        if (index < 0) return null;
        var on = index;
        if (sig[index].IsKeyword("AND") || sig[index].IsKeyword("OR"))
        {
            on = -1;
            for (int i = index - 1, depth = 0; i >= 0; i--)
            {
                var t = sig[i];
                if (t.Kind == TokenKind.CloseParen) depth++;
                else if (t.Kind == TokenKind.OpenParen && depth-- == 0) return null;
                else if (depth > 0 || t.Kind != TokenKind.Keyword) continue;
                else if (t.IsKeyword("ON")) { on = i; break; }
                else if (!(t.IsKeyword("AND") || t.IsKeyword("OR") || t.IsKeyword("NOT") || t.IsKeyword("IS") || t.IsKeyword("NULL") ||
                           t.IsKeyword("IN") || t.IsKeyword("LIKE") || t.IsKeyword("BETWEEN"))) return null;
            }
        }

        if (on < 0 || !sig[on].IsKeyword("ON")) return null;
        var start = sig[on].Start;
        return tables.Where(t => t.Position < start).OrderByDescending(t => t.Position).FirstOrDefault();
    }

    /// <summary>"S.Barcode = |" or "Barcode <> |": the column before the comparison.</summary>
    private static ComparedColumn? ComparedBefore(List<Token> sig, int index)
    {
        // Operators are one character each: "<>" and ">=" are two tokens.
        static bool Comparison(Token t) => t.Kind == TokenKind.Operator && t.Text is "=" or "<" or ">" or "!";
        if (index < 1 || !Comparison(sig[index])) return null;
        var n = Comparison(sig[index - 1]) ? index - 2 : index - 1;
        if (n < 0 || !sig[n].IsName) return null;
        var qualified = n >= 2 && sig[n - 1].Kind == TokenKind.Dot && sig[n - 2].IsName;
        return new ComparedColumn(qualified ? sig[n - 2].Name : null, sig[n].Name);
    }

    /// <summary>True when <c>sig[index]</c> is the alias of a table in scope, or the closing parenthesis of its WITH (...) hints.</summary>
    private static bool EndsTable(List<Token> sig, int index, List<TableRef> tables)
    {
        var t = sig[index];
        if (t.IsName) return tables.Any(table => table.AliasEnd == t.End);
        if (t.Kind != TokenKind.CloseParen) return false;
        for (int i = index - 1, depth = 0; i >= 0; i--)
        {
            if (sig[i].Kind == TokenKind.CloseParen) depth++;
            else if (sig[i].Kind == TokenKind.OpenParen && depth-- == 0) return IsHintParen(sig, i);
        }

        return false;
    }

    /// <summary>"dbo.T WITH (" or "T AS X WITH (": the parenthesis that opens a table's hints.</summary>
    private static bool IsHintParen(List<Token> sig, int index) =>
        index >= 2 && sig[index - 1].IsKeyword("WITH") && sig[index - 2].IsName;

    /// <summary>T-SQL rejects an alias on the target of INSERT INTO, UPDATE, DELETE FROM and TRUNCATE TABLE.</summary>
    private static bool AliasAllowedAfter(List<Token> sig, int index)
    {
        var t = sig[index];
        var previous = index > 0 ? sig[index - 1] : null;
        if (t.Kind == TokenKind.Comma) return true;
        if (t.IsKeyword("FROM")) return previous is null || !previous.IsKeyword("DELETE");
        if (t.IsKeyword("INTO")) return previous is not null && previous.IsKeyword("MERGE");
        return t.IsKeyword("USING") || t.IsKeyword("APPLY") || t.IsKeyword("MERGE");
    }

    private static CaretContext Empty(int caret, string? useDatabase, bool insideStringOrComment) =>
        new(ClauseKind.None, Array.Empty<string>(), "", caret, 0, Array.Empty<TableRef>(), useDatabase, insideStringOrComment);

    private static string Unbracket(string typed)
    {
        var close = typed[0] == '[' ? ']' : '"';
        var inner = typed.Substring(1);
        if (inner.EndsWith(close.ToString(), StringComparison.Ordinal))
        {
            inner = inner.Substring(0, inner.Length - 1);
        }

        return inner.Replace(new string(close, 2), close.ToString());
    }

    /// <summary>What kind of list belongs after <c>sig[index]</c>.</summary>
    private static ClauseKind Classify(List<Token> sig, int index)
    {
        if (index < 0)
        {
            return ClauseKind.None;
        }

        var t = sig[index];
        switch (t.Kind)
        {
            case TokenKind.Keyword when t.IsKeyword("JOIN"):
                return ClauseKind.Join;
            case TokenKind.Keyword when t.IsKeyword("USE"):
                return ClauseKind.Database;
            case TokenKind.Keyword when t.IsKeyword("EXEC") || t.IsKeyword("EXECUTE"):
                return ClauseKind.Procedure;
            case TokenKind.Keyword when TableSourceKeywords.Contains(t.Text):
                return ClauseKind.TableSource;
            case TokenKind.Keyword when ColumnKeywords.Contains(t.Text):
                return ClauseKind.Column;
            case TokenKind.Comma:
                return ClassifyComma(sig, index);
            case TokenKind.OpenParen:
                if (IsHintParen(sig, index)) return ClauseKind.TableHint;
                if (index > 0 && sig[index - 1].IsKeyword("OPTION")) return ClauseKind.QueryHint;
                // "FROM (" opens a derived table, not an expression.
                return index > 0 && sig[index - 1].Kind == TokenKind.Keyword && TableStarters.Contains(sig[index - 1].Text)
                    ? ClauseKind.None
                    : ClauseKind.Column;
            case TokenKind.Operator:
                // "select * |" and "t.* |" end a select item; any other operator wants an operand.
                if (t.Text == "*" && index > 0 && (sig[index - 1].IsKeyword("SELECT") || sig[index - 1].Kind is TokenKind.Comma or TokenKind.Dot))
                {
                    return ClauseKind.None;
                }

                return ClauseKind.Column;
            default:
                return ClauseKind.None;
        }
    }

    /// <summary>A comma continues whichever list the nearest enclosing clause keyword started.</summary>
    private static ClauseKind ClassifyComma(List<Token> sig, int commaIndex)
    {
        var depth = 0;
        for (var i = commaIndex - 1; i >= 0; i--)
        {
            var t = sig[i];
            if (t.Kind == TokenKind.CloseParen)
            {
                depth++;
            }
            else if (t.Kind == TokenKind.OpenParen)
            {
                if (depth == 0)
                {
                    // Table or query hints, or else function arguments, an IN list, a column list.
                    return IsHintParen(sig, i) ? ClauseKind.TableHint
                        : i > 0 && sig[i - 1].IsKeyword("OPTION") ? ClauseKind.QueryHint
                        : ClauseKind.Column;
                }

                depth--;
            }
            else if (depth == 0 && t.Kind == TokenKind.Keyword)
            {
                if (FromListKeywords.Contains(t.Text)) return ClauseKind.TableSource;
                if (ExpressionListKeywords.Contains(t.Text)) return ClauseKind.Column;
            }
            else if (depth == 0 && t.Kind == TokenKind.Semicolon)
            {
                break;
            }
        }

        return ClauseKind.None;
    }

    /// <summary>Keywords that end a query level at its own depth: a new statement or another set-operation branch.</summary>
    private static readonly HashSet<string> QueryEnders = new(StringComparer.OrdinalIgnoreCase)
        { "SELECT", "UNION", "EXCEPT", "INTERSECT", "INSERT", "UPDATE", "DELETE", "MERGE", "DECLARE", "EXEC", "EXECUTE",
          "IF", "WHILE", "BEGIN", "USE", "CREATE", "ALTER", "DROP", "TRUNCATE", "PRINT", "RETURN", "GO", "SET" };

    private static readonly HashSet<string> FromEnders = new(StringComparer.OrdinalIgnoreCase)
        { "WHERE", "GROUP", "ORDER", "HAVING", "OPTION", "FOR", "WINDOW" };

    /// <summary>
    /// The tables of the one SELECT that owns <paramref name="position"/>: its own FROM, JOIN and
    /// APPLY items only, not those of subqueries, of other branches of a UNION, or of other
    /// statements in the batch. Empty when no SELECT owns the position (count(*), a multiplication).
    /// </summary>
    public static IReadOnlyList<TableRef> TablesOfQueryAt(string text, int position)
    {
        var sig = BatchAround(SqlTokenizer.Tokenize(text), position).Where(t => !t.IsTrivia).ToList();
        var select = -1;
        var depth = 0;
        for (var i = sig.FindLastIndex(t => t.Start < position); i >= 0; i--)
        {
            var t = sig[i];
            if (t.Kind == TokenKind.CloseParen && t.End <= position)
            {
                depth++;
            }
            else if (t.Kind == TokenKind.OpenParen)
            {
                if (depth == 0) return Array.Empty<TableRef>();
                depth--;
            }
            else if (depth == 0 && t.IsKeyword("SELECT"))
            {
                select = i;
                break;
            }
            else if (depth == 0 && t.Kind == TokenKind.Semicolon)
            {
                break;
            }
        }

        return select < 0 ? Array.Empty<TableRef>() : TablesOf(sig, select);
    }

    /// <summary>Words that start a query or a statement whose tables a name can refer to.</summary>
    private static readonly HashSet<string> QueryStarters = new(StringComparer.OrdinalIgnoreCase)
        { "SELECT", "UPDATE", "DELETE", "INSERT", "MERGE" };

    /// <summary>
    /// The query or statement holding the caret, then each one it is nested in (a subquery's
    /// outer query), with their tables. Stops at the start of the statement, so the tables of
    /// another statement in the same batch never leak in.
    /// </summary>
    private static List<(string Statement, List<TableRef> Tables, int Start)> QueriesAround(List<Token> sig, int caret)
    {
        var queries = new List<(string, List<TableRef>, int)>();
        var depth = 0;
        var found = false; // this nesting level already has its query
        for (var i = sig.FindLastIndex(t => t.Start < caret); i >= 0; i--)
        {
            var t = sig[i];
            if (t.Kind == TokenKind.CloseParen) depth++;
            else if (t.Kind == TokenKind.OpenParen)
            {
                if (depth > 0) depth--;
                else found = false; // out to the enclosing level
            }
            else if (depth == 0 && t.Kind == TokenKind.Semicolon) break;
            else if (depth == 0 && !found && t.Kind == TokenKind.Keyword && QueryStarters.Contains(t.Text) &&
                     !(i > 0 && sig[i - 1].IsKeyword("THEN"))) // MERGE ... WHEN MATCHED THEN UPDATE belongs to the MERGE
            {
                queries.Add((t.Text.ToUpperInvariant(), TablesOf(sig, i), i));
                found = true;
            }
        }

        return queries;
    }

    /// <summary>
    /// The tables of the query or statement starting at <c>sig[start]</c>: the target of INSERT,
    /// UPDATE, DELETE or MERGE, and its own FROM, JOIN, APPLY and USING items, not those of
    /// subqueries or of other branches of a UNION.
    /// </summary>
    internal static List<TableRef> TablesOf(List<Token> sig, int start)
    {
        var tables = new List<TableRef>();
        var statement = sig[start];
        if (!statement.IsKeyword("SELECT"))
        {
            // UPDATE t, DELETE t FROM ..., INSERT [INTO] t, MERGE [INTO] t; DELETE FROM t is read below.
            var target = start + 1;
            if (target < sig.Count && sig[target].IsKeyword("INTO")) target++;
            if (TryReadTable(sig, target, out var written)) tables.Add(written);
        }

        var depth = 0;
        var caseDepth = 0;
        var inFrom = false;
        for (var i = start + 1; i < sig.Count; i++)
        {
            var t = sig[i];
            if (t.Kind == TokenKind.OpenParen) { depth++; continue; }
            if (t.Kind == TokenKind.CloseParen)
            {
                if (depth == 0) break; // the end of the subquery this query belongs to
                depth--;
                continue;
            }

            if (depth > 0) continue;
            if (t.Kind == TokenKind.Semicolon) break;
            if (t.Kind == TokenKind.Comma)
            {
                if (inFrom && TryReadTable(sig, i + 1, out var listed)) tables.Add(listed);
                continue;
            }

            if (t.Kind != TokenKind.Keyword) continue;
            if (t.IsKeyword("CASE")) { caseDepth++; continue; }
            if (t.IsKeyword("END"))
            {
                if (caseDepth == 0) break;
                caseDepth--;
                continue;
            }

            if ((QueryEnders.Contains(t.Text) && !(t.IsKeyword("SET") && statement.IsKeyword("UPDATE"))) ||
                (t.IsKeyword("WITH") && !(i + 1 < sig.Count && sig[i + 1].Kind == TokenKind.OpenParen)))
            {
                break;
            }

            if (t.IsKeyword("FROM")) inFrom = true;
            else if (FromEnders.Contains(t.Text)) inFrom = false;
            if ((t.IsKeyword("FROM") || t.IsKeyword("JOIN") || t.IsKeyword("APPLY") || t.IsKeyword("USING")) && TryReadTable(sig, i + 1, out var table))
            {
                tables.Add(table);
            }
        }

        return tables;
    }
    internal static bool TryReadTable(List<Token> sig, int i, out TableRef table)
    {
        table = null!;
        if (i >= sig.Count || !(sig[i].IsName || sig[i].Kind == TokenKind.Variable))
        {
            return false;
        }

        var position = sig[i].Start;
        var nameEnd = sig[i].End;
        var parts = new List<string> { sig[i].Name };
        i++;
        while (i < sig.Count && sig[i].Kind == TokenKind.Dot)
        {
            if (i + 1 < sig.Count && sig[i + 1].IsName)
            {
                parts.Add(sig[i + 1].Name);
                nameEnd = sig[i + 1].End;
                i += 2;
            }
            else if (i + 1 < sig.Count && sig[i + 1].Kind == TokenKind.Dot)
            {
                parts.Add("");
                i++;
            }
            else
            {
                break; // "dbo." still being typed
            }
        }

        // A table-valued function call: skip its arguments.
        if (i < sig.Count && sig[i].Kind == TokenKind.OpenParen)
        {
            var depth = 0;
            for (; i < sig.Count; i++)
            {
                if (sig[i].Kind == TokenKind.OpenParen) depth++;
                else if (sig[i].Kind == TokenKind.CloseParen && --depth == 0)
                {
                    i++;
                    break;
                }
            }
        }

        if (i < sig.Count && sig[i].IsKeyword("AS"))
        {
            i++;
        }

        var alias = i < sig.Count && sig[i].IsName ? sig[i].Name : null;
        var aliasEnd = alias is null ? -1 : sig[i].End;
        var name = parts[parts.Count - 1];
        if (name.Length == 0)
        {
            return false;
        }

        string? Part(int fromRight)
        {
            var index = parts.Count - 1 - fromRight;
            return index >= 0 && parts[index].Length > 0 ? parts[index] : null;
        }

        table = new TableRef(Part(3), Part(2), Part(1), name, alias, position, nameEnd, aliasEnd);
        return true;
    }

    private static string? FindUseDatabase(IReadOnlyList<Token> all, int caret)
    {
        string? database = null;
        Token? previous = null;
        foreach (var t in all)
        {
            if (t.Start >= caret) break;
            if (t.IsTrivia) continue;
            if (previous is not null && previous.IsKeyword("USE") && t.IsName && t.End <= caret)
            {
                database = t.Name;
            }

            previous = t;
        }

        return database;
    }

    /// <summary>The tokens of the batch holding the caret; GO alone at the start of a line separates batches.</summary>
    internal static List<Token> BatchAround(IReadOnlyList<Token> all, int caret)
    {
        var start = 0;
        var end = all.Count;
        for (var i = 0; i < all.Count; i++)
        {
            if (!IsBatchSeparator(all, i)) continue;
            if (all[i].End <= caret)
            {
                start = i + 1;
            }
            else if (all[i].Start >= caret)
            {
                end = i;
                break;
            }
        }

        return all.Skip(start).Take(end - start).ToList();
    }

    private static bool IsBatchSeparator(IReadOnlyList<Token> all, int i)
    {
        if (!all[i].IsKeyword("GO")) return false;
        if (i == 0) return true;
        var previous = all[i - 1];
        return previous.Kind == TokenKind.Whitespace && previous.Text.IndexOfAny(new[] { '\n', '\r' }) >= 0;
    }
}
