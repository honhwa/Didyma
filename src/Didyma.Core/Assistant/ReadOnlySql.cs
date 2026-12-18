using System;
using System.Collections.Generic;
using System.Text;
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

    private static readonly Regex GoLine = new(@"^\s*GO(\s+\d+)?\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// True when every statement in <paramref name="sql"/> starts with SELECT or WITH and contains
    /// none of the write, DDL, admin or dynamic-SQL keywords, and calls no sp_/xp_ procedure.
    /// Text inside a comment or string literal is never checked. Empty text is not read-only.
    /// </summary>
    public static bool IsReadOnly(string sql)
    {
        var any = false;
        foreach (var batch in SplitBatches(sql))
        {
            foreach (var statement in SplitStatements(batch))
            {
                if (statement.Count == 0) continue;
                any = true;
                if (!IsReadOnlyStatement(statement)) return false;
            }
        }

        return any;
    }

    private static bool IsReadOnlyStatement(List<Token> statement)
    {
        var first = statement[0];
        if (first.Kind != TokenKind.Keyword || !(first.IsKeyword("SELECT") || first.IsKeyword("WITH")))
        {
            return false;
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

    /// <summary>The statements of a batch, split on ';'; each list holds only the non-trivia tokens.</summary>
    private static IEnumerable<List<Token>> SplitStatements(string batch)
    {
        var statement = new List<Token>();
        foreach (var token in SqlTokenizer.Tokenize(batch))
        {
            if (token.Kind == TokenKind.Semicolon)
            {
                yield return statement;
                statement = new List<Token>();
            }
            else if (!token.IsTrivia)
            {
                statement.Add(token);
            }
        }

        yield return statement;
    }

    /// <summary>The batches of a script, split on a line that is GO alone, optionally followed by a count.</summary>
    private static IEnumerable<string> SplitBatches(string sql)
    {
        var current = new StringBuilder();
        foreach (var rawLine in sql.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (GoLine.IsMatch(line))
            {
                yield return current.ToString();
                current.Clear();
            }
            else
            {
                current.Append(line).Append('\n');
            }
        }

        yield return current.ToString();
    }
}
