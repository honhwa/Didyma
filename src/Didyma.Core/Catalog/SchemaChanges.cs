using System;
using System.Collections.Generic;
using System.Linq;
using Didyma.Core.Parsing;

namespace Didyma.Core.Catalog;

/// <summary>Which cached catalogs a script makes stale when it runs, so only those are read again.</summary>
public static class SchemaChanges
{
    private static readonly HashSet<string> Kinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "TABLE", "VIEW", "PROC", "PROCEDURE", "FUNCTION", "SYNONYM", "SCHEMA", "TYPE", "SEQUENCE",
    };

    /// <summary>The list of databases itself, when the script creates, drops or renames one.</summary>
    public const string DatabaseList = "";

    /// <summary>
    /// The databases whose objects or columns the script changes when run in <paramref name="database"/>:
    /// CREATE, ALTER and DROP of tables, views, routines and the like, SELECT … INTO and sp_rename,
    /// following its USE statements. #temp tables and table variables change nothing.
    /// </summary>
    public static IReadOnlyCollection<string> Of(string text, string? database)
    {
        var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tokens = SqlTokenizer.Tokenize(text).Where(t => !t.IsTrivia).ToList();
        var current = database;
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.IsKeyword("USE") && i + 1 < tokens.Count && tokens[i + 1].IsName)
            {
                current = tokens[i + 1].Name;
            }
            else if (Is(token, "CREATE") || Is(token, "ALTER") || Is(token, "DROP"))
            {
                var next = i + 1;
                if (next + 1 < tokens.Count && Is(tokens[next], "OR") && Is(tokens[next + 1], "ALTER")) next += 2;
                if (next >= tokens.Count) continue;
                if (Is(tokens[next], "DATABASE"))
                {
                    if (!Is(token, "ALTER")) changed.Add(DatabaseList);
                }
                else if (Kinds.Contains(tokens[next].Text) && !IsLocal(tokens, next + 1))
                {
                    Add(changed, current);
                }
            }
            else if (token.IsKeyword("INTO") && i > 0 && !Is(tokens[i - 1], "INSERT") && !Is(tokens[i - 1], "MERGE") && !IsLocal(tokens, i + 1))
            {
                Add(changed, current);
            }
            else if (token.IsName && string.Equals(token.Name, "sp_rename", StringComparison.OrdinalIgnoreCase))
            {
                Add(changed, current);
            }
        }

        return changed;
    }

    private static bool Is(Token token, string word) => string.Equals(token.Text, word, StringComparison.OrdinalIgnoreCase);

    // #temp tables and @table variables: "IF EXISTS" may come first in DROP TABLE IF EXISTS #x.
    private static bool IsLocal(IReadOnlyList<Token> tokens, int i)
    {
        if (i + 1 < tokens.Count && Is(tokens[i], "IF") && Is(tokens[i + 1], "EXISTS")) i += 2;
        return i < tokens.Count && (tokens[i].Text.StartsWith("#", StringComparison.Ordinal) || tokens[i].Kind == TokenKind.Variable);
    }

    private static void Add(HashSet<string> changed, string? database)
    {
        if (!string.IsNullOrEmpty(database)) changed.Add(database!);
    }
}
