using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using Didyma.Core.Parsing;

namespace Didyma.Core.Assistant;

/// <summary>Decides whether a script only reads: the gate the assistant checks before it may run a statement.</summary>
public static class ReadOnlySql
{
    /// <summary>Keywords (or identifiers of the same text) that make a statement a write, DDL, admin command or dynamic SQL.</summary>
    private static readonly HashSet<string> DeniedWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "INSERT", "UPDATE", "DELETE", "MERGE", "TRUNCATE", "DROP", "ALTER", "CREATE", "EXEC", "EXECUTE",
        "GRANT", "REVOKE", "DENY", "BACKUP", "RESTORE", "DBCC", "KILL", "SHUTDOWN", "RECONFIGURE",
        "OPENROWSET", "OPENQUERY", "OPENDATASOURCE", "SET", "USE", "BEGIN", "COMMIT", "ROLLBACK",
        "DECLARE", "WAITFOR", "BULK", "INTO",
    };

    // Every character a line may end at, the Unicode ones too: the raw pass below errs towards more lines.
    private static readonly char[] LineBreaks = { '\r', '\n', '\u0085', '\u2028', '\u2029' };

    // A line SSMS's batch parser may take for a batch separator, whatever Didyma's tokenizer makes of it. It fails
    // closed: any line starting with the word GO counts, and only one the tokenizer also takes for a separator is let go.
    private static readonly Regex GoLine = new(@"^\s*GO\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// True when every statement in <paramref name="sql"/> starts with SELECT or WITH and contains
    /// none of the write, DDL, admin or dynamic-SQL keywords, calls no sp_/xp_ procedure and draws no
    /// sequence value. The whole script is tokenized once, so a GO or ';' inside a string, bracketed
    /// name or comment is just text and never splits a statement. An unclosed string, bracketed
    /// name or block comment makes the rest of the script unsure, hence not read-only. So does
    /// anything SSMS itself may act on before the server sees it: a SQLCMD command (a line starting
    /// with ':' or '!!'), a SQLCMD variable ($(name)), a line that reads as GO but is not a separator
    /// to the tokenizer (inside a string or comment), and a GO that repeats its batch.
    /// Empty text is not read-only.
    /// </summary>
    public static bool IsReadOnly(string sql)
    {
        if (sql.IndexOf("$(", StringComparison.Ordinal) >= 0) return false;
        var goLines = new HashSet<int>(); // where each line that reads as GO starts
        for (var start = 0; start <= sql.Length;)
        {
            var end = sql.IndexOfAny(LineBreaks, start);
            if (end < 0) end = sql.Length;
            // A byte order mark or zero-width space is invisible: it must not hide a command after it.
            var command = sql.Substring(start, end - start).Replace("\uFEFF", "").Replace("\u200B", "").TrimStart();
            if (command.StartsWith(":", StringComparison.Ordinal) || command.StartsWith("!!", StringComparison.Ordinal)) return false;
            if (GoLine.IsMatch(command)) goLines.Add(start);
            start = end + 1;
        }

        var tokens = SqlTokenizer.Tokenize(sql);
        foreach (var token in tokens)
        {
            if (IsUnsafelyUnterminated(token)) return false;
        }

        var any = false;
        var statement = new List<Token>();
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            var isGo = TryGoSeparator(tokens, i, out var end);
            if (token.Kind == TokenKind.Semicolon || isGo)
            {
                if (statement.Count > 0)
                {
                    any = true;
                    if (!IsReadOnlyStatement(statement)) return false;
                }

                statement = new List<Token>();
                if (isGo)
                {
                    // GO n runs its batch n times.
                    if (end != i && !(long.TryParse(tokens[end].Text, NumberStyles.None, CultureInfo.InvariantCulture, out var count) && count <= 1)) return false;
                    goLines.Remove(token.Start == 0 ? 0 : sql.LastIndexOfAny(LineBreaks, token.Start - 1) + 1);
                    i = end;
                }

                continue;
            }

            if (!token.IsTrivia) statement.Add(token);
        }

        if (statement.Count > 0)
        {
            any = true;
            if (!IsReadOnlyStatement(statement)) return false;
        }

        return any && goLines.Count == 0;
    }

    private static bool IsReadOnlyStatement(List<Token> statement)
    {
        var first = statement[0];
        if (first.Kind != TokenKind.Keyword || !(first.IsKeyword("SELECT") || first.IsKeyword("WITH")))
        {
            return false;
        }

        for (var i = 0; i + 2 < statement.Count; i++)
        {
            // NEXT VALUE FOR advances a sequence: a write, though it sits in a SELECT.
            if (Is(statement[i], "NEXT") && Is(statement[i + 1], "VALUE") && Is(statement[i + 2], "FOR")) return false;
        }

        foreach (var token in statement)
        {
            if (token.Kind is not (TokenKind.Keyword or TokenKind.Identifier)) continue;
            if (DeniedWords.Contains(token.Text)) return false;
            if (token.Kind == TokenKind.Identifier &&
                (token.Text.StartsWith("sp_", StringComparison.OrdinalIgnoreCase) || token.Text.StartsWith("xp_", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
        }

        return true;
    }

    private static bool Is(Token token, string word) => string.Equals(token.Text, word, StringComparison.OrdinalIgnoreCase);

    /// <summary>An unclosed string, bracketed name or block comment: what follows it is unsure, so not read-only.
    /// A line comment is excluded: the tokenizer always reports it as unterminated, closed by its line's end, not by a delimiter.</summary>
    private static bool IsUnsafelyUnterminated(Token token)
    {
        if (token.IsTerminated) return false;
        return token.Kind is TokenKind.String or TokenKind.QuotedIdentifier ||
               (token.Kind == TokenKind.Comment && token.Text.StartsWith("/*", StringComparison.Ordinal));
    }

    /// <summary>
    /// True when <c>tokens[i]</c> is a GO keyword token alone on its line, optionally followed by a
    /// count. <paramref name="end"/> is the index of that count token, else <paramref name="i"/>.
    /// </summary>
    private static bool TryGoSeparator(IReadOnlyList<Token> tokens, int i, out int end)
    {
        end = i;
        if (!tokens[i].IsKeyword("GO")) return false;
        if (!IsLineStart(tokens, i)) return false;

        var j = i + 1;
        if (j < tokens.Count && tokens[j].Kind == TokenKind.Whitespace && !HasNewline(tokens[j].Text)) j++;
        if (j < tokens.Count && tokens[j].Kind == TokenKind.Number)
        {
            end = j;
            j++;
        }

        for (; j < tokens.Count; j++)
        {
            var t = tokens[j];
            if (t.Kind == TokenKind.Whitespace)
            {
                if (HasNewline(t.Text)) return true;
                continue;
            }

            if (t.Kind == TokenKind.Comment) continue;
            return false;
        }

        return true;
    }

    /// <summary>True when only whitespace and comments lie between <c>tokens[i]</c> and the start of its line (or of the script).</summary>
    private static bool IsLineStart(IReadOnlyList<Token> tokens, int i)
    {
        for (var j = i - 1; j >= 0; j--)
        {
            var t = tokens[j];
            if (t.Kind == TokenKind.Whitespace)
            {
                if (HasNewline(t.Text)) return true;
                continue;
            }

            if (t.Kind == TokenKind.Comment) continue;
            return false;
        }

        return true;
    }

    private static bool HasNewline(string text) => text.IndexOf('\n') >= 0 || text.IndexOf('\r') >= 0;
}
