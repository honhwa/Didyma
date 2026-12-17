using System;
using System.Collections.Generic;
using System.Linq;
using Didyma.Core.Parsing;

namespace Didyma.Core.Safety;

/// <param name="Line">1-based line, in the analysed text, of the statement's first word.</param>
/// <param name="Description">What it does, e.g. "DELETE dbo.Orders without WHERE" or "DROP TABLE dbo.Orders".</param>
public sealed record DangerousStatement(int Line, string Description);

/// <summary>
/// Finds the statements worth a second look before they run: DELETE or UPDATE without a WHERE
/// of their own (one inside a subquery does not count), DROP and TRUNCATE TABLE. Strings and
/// comments are ignored, and so are temp tables, table variables and the bodies of procedures,
/// functions, triggers and views being created (they do not run now). "-- nowarn" on the line
/// where a statement starts silences it; on a line of its own it silences everything up to an
/// "-- endwarn" line or the end of the text.
/// </summary>
public static class DangerousStatements
{
    private static readonly HashSet<string> DropKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "TABLE", "DATABASE", "VIEW", "PROCEDURE", "PROC", "FUNCTION", "SCHEMA", "TRIGGER", "INDEX", "SYNONYM",
        "TYPE", "SEQUENCE", "COLUMN", "USER", "LOGIN", "ROLE", "ASSEMBLY",
    };

    /// <summary>Words that begin the next statement, so a WHERE after them is not the DELETE's or UPDATE's.</summary>
    private static readonly HashSet<string> StatementStarts = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "INSERT", "UPDATE", "DELETE", "MERGE", "DROP", "TRUNCATE", "CREATE", "ALTER", "EXEC", "EXECUTE",
        "DECLARE", "IF", "WHILE", "BEGIN", "PRINT", "RETURN", "USE", "COMMIT", "ROLLBACK", "SAVE", "RAISERROR",
        "THROW", "OPEN", "CLOSE", "FETCH", "DEALLOCATE", "WAITFOR", "GOTO", "BREAK", "CONTINUE", "GRANT", "REVOKE",
        "DENY", "BACKUP", "RESTORE", "DBCC", "KILL", "CHECKPOINT", "RECONFIGURE", "SHUTDOWN", "GO",
    };

    /// <summary>A DELETE or UPDATE after these is a permission, trigger event, cascade, cursor or MERGE action.</summary>
    private static readonly HashSet<string> NotAStatementAfter = new(StringComparer.OrdinalIgnoreCase)
    {
        "FOR", "AFTER", "OF", "ON", "GRANT", "DENY", "REVOKE", "THEN",
    };

    private static readonly HashSet<string> ModuleKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "PROC", "PROCEDURE", "FUNCTION", "TRIGGER", "VIEW",
    };

    public static IReadOnlyList<DangerousStatement> Find(string sql)
    {
        var all = SqlTokenizer.Tokenize(sql);
        var words = new List<Token>();
        var lines = new List<int>();
        var comments = new List<(Token Token, int Line)>();
        var line = 1;
        foreach (var token in all)
        {
            if (token.Kind == TokenKind.Comment) comments.Add((token, line));
            else if (!token.IsTrivia)
            {
                words.Add(token);
                lines.Add(line);
            }

            line += token.Text.Count(c => c == '\n');
        }

        var silenced = SilencedRanges(comments, new HashSet<int>(lines));
        var found = new List<DangerousStatement>();
        var batchStart = true;
        var skipBatch = false;
        for (var i = 0; i < words.Count; i++)
        {
            if (IsGo(words, lines, i))
            {
                batchStart = true;
                skipBatch = false;
                continue;
            }

            if (batchStart)
            {
                batchStart = false;
                skipBatch = IsModuleDefinition(words, i);
            }

            if (skipBatch) continue;
            var description = Describe(words, i);
            if (description is not null && !silenced.Any(r => lines[i] >= r.From && lines[i] <= r.To))
            {
                found.Add(new DangerousStatement(lines[i], description));
            }
        }

        return found;
    }

    private static string? Describe(List<Token> words, int i)
    {
        var word = words[i];
        if (word.Kind is not (TokenKind.Keyword or TokenKind.Identifier)) return null;
        var previous = i > 0 ? words[i - 1] : null;
        if (previous?.Kind is TokenKind.Dot or TokenKind.Comma) return null;
        var next = At(words, i + 1);

        switch (word.Text.ToUpperInvariant())
        {
            case "DELETE":
            case "UPDATE":
                if (previous is not null && NotAStatementAfter.Contains(previous.Text)) return null;
                // IF UPDATE(column) in a trigger, and UPDATE STATISTICS.
                if (next is null || next.Kind == TokenKind.OpenParen || next.Text.Equals("STATISTICS", StringComparison.OrdinalIgnoreCase)) return null;
                var isDelete = word.Text.Equals("DELETE", StringComparison.OrdinalIgnoreCase);
                var j = SkipTop(words, i + 1);
                if (isDelete && Is(At(words, j), "FROM")) j++;
                var target = ReadNames(words, j, list: false);
                if (IsTemporary(target) || HasOwnWhere(words, i, isUpdate: !isDelete)) return null;
                return target.Length == 0 ? $"{word.Text.ToUpperInvariant()} without WHERE" : $"{word.Text.ToUpperInvariant()} {target} without WHERE";

            case "DROP":
                if (next is null || !DropKinds.Contains(next.Text)) return null;
                var k = i + 2;
                if (Is(At(words, k), "IF") && Is(At(words, k + 1), "EXISTS")) k += 2;
                var dropped = ReadNames(words, k, list: true);
                return IsTemporary(dropped) ? null : $"DROP {next.Text.ToUpperInvariant()} {dropped}".TrimEnd();

            case "TRUNCATE":
                if (!Is(next, "TABLE")) return null;
                var truncated = ReadNames(words, i + 2, list: false);
                return IsTemporary(truncated) ? null : $"TRUNCATE TABLE {truncated}".TrimEnd();

            default:
                return null;
        }
    }

    /// <summary>Whether the DELETE or UPDATE at <paramref name="start"/> has a WHERE at its own level, before the next statement.</summary>
    private static bool HasOwnWhere(List<Token> words, int start, bool isUpdate)
    {
        var depth = 0;
        var caseDepth = 0;
        var sawSet = false;
        for (var k = start + 1; k < words.Count; k++)
        {
            var token = words[k];
            if (token.Kind == TokenKind.OpenParen) depth++;
            else if (token.Kind == TokenKind.CloseParen && --depth < 0) return false;
            else if (token.Kind == TokenKind.Semicolon && depth == 0) return false;
            if (depth > 0 || token.Kind is not (TokenKind.Keyword or TokenKind.Identifier)) continue;

            switch (token.Text.ToUpperInvariant())
            {
                case "WHERE":
                    return true;
                case "CASE":
                    caseDepth++;
                    break;
                case "END":
                    if (caseDepth == 0) return false;
                    caseDepth--;
                    break;
                case "ELSE":
                    if (caseDepth == 0) return false;
                    break;
                case "SET":
                    if (!isUpdate || sawSet) return false;
                    sawSet = true;
                    break;
                default:
                    if (StatementStarts.Contains(token.Text)) return false;
                    break;
            }
        }

        return false;
    }

    /// <summary>Skips TOP (n) [PERCENT] or TOP n.</summary>
    private static int SkipTop(List<Token> words, int j)
    {
        if (!Is(At(words, j), "TOP")) return j;
        j++;
        if (At(words, j)?.Kind == TokenKind.OpenParen)
        {
            var depth = 0;
            for (; j < words.Count; j++)
            {
                if (words[j].Kind == TokenKind.OpenParen) depth++;
                else if (words[j].Kind == TokenKind.CloseParen && --depth == 0) break;
            }
        }

        j++;
        return Is(At(words, j), "PERCENT") ? j + 1 : j;
    }

    /// <summary>A multi-part name as written (server.db.schema.table, db..table); with <paramref name="list"/>, a comma-separated list of them.</summary>
    private static string ReadNames(List<Token> words, int j, bool list)
    {
        var text = "";
        var expectName = true;
        while (At(words, j) is { } token)
        {
            if (token.Kind == TokenKind.Dot) expectName = true;
            else if (expectName && (token.IsName || token.Kind == TokenKind.Variable)) expectName = false;
            else if (list && token.Kind == TokenKind.Comma && !expectName && At(words, j + 1) is { IsName: true })
            {
                text += ", ";
                expectName = true;
                j++;
                continue;
            }
            else break;

            text += token.Text;
            j++;
        }

        return text;
    }

    private static bool IsTemporary(string target) => target.StartsWith("#", StringComparison.Ordinal) || target.StartsWith("@", StringComparison.Ordinal);

    /// <summary>CREATE [OR ALTER] or ALTER of a procedure, function, trigger or view: the rest of the batch is its body.</summary>
    private static bool IsModuleDefinition(List<Token> words, int i)
    {
        if (Is(At(words, i), "CREATE"))
        {
            i++;
            if (Is(At(words, i), "OR") && Is(At(words, i + 1), "ALTER")) i += 2;
        }
        else if (Is(At(words, i), "ALTER"))
        {
            i++;
        }
        else
        {
            return false;
        }

        return At(words, i) is { } kind && ModuleKinds.Contains(kind.Text);
    }

    /// <summary>GO separates batches only as the first word of its line.</summary>
    private static bool IsGo(List<Token> words, List<int> lines, int i) =>
        Is(words[i], "GO") && (i == 0 || lines[i - 1] < lines[i]);

    private static List<(int From, int To)> SilencedRanges(List<(Token Token, int Line)> comments, HashSet<int> codeLines)
    {
        var ranges = new List<(int From, int To)>();
        int? blockStart = null;
        foreach (var (token, line) in comments)
        {
            var text = token.Text.StartsWith("--", StringComparison.Ordinal)
                ? token.Text.Substring(2)
                : token.Text.Substring(2, Math.Max(0, token.Text.Length - (token.IsTerminated ? 4 : 2)));
            text = text.Trim();
            if (StartsWithWord(text, "nowarn"))
            {
                if (codeLines.Contains(line)) ranges.Add((line, line));
                else blockStart ??= line;
            }
            else if (StartsWithWord(text, "endwarn") && blockStart is { } from)
            {
                ranges.Add((from, line));
                blockStart = null;
            }
        }

        if (blockStart is { } open) ranges.Add((open, int.MaxValue));
        return ranges;
    }

    private static bool StartsWithWord(string text, string word) =>
        text.StartsWith(word, StringComparison.OrdinalIgnoreCase) && (text.Length == word.Length || !char.IsLetterOrDigit(text[word.Length]));

    private static Token? At(List<Token> words, int i) => i < words.Count ? words[i] : null;

    private static bool Is(Token? token, string word) =>
        token is { Kind: TokenKind.Keyword or TokenKind.Identifier } && token.Text.Equals(word, StringComparison.OrdinalIgnoreCase);
}
