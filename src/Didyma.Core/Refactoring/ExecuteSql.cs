using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Didyma.Core.Expansion;
using Didyma.Core.Parsing;

namespace Didyma.Core.Refactoring;

/// <summary>
/// Turns a parameterized call as Profiler, Extended Events or an ORM logs it,
/// <c>EXEC sp_executesql N'SELECT … WHERE Id = @id', N'@id INT', @id = 5</c>, into a script that
/// runs on its own: one DECLARE per parameter with its value, then the statement unquoted.
/// </summary>
public static class ExecuteSql
{
    /// <summary>The edit that replaces the first sp_executesql call in <paramref name="text"/>, or null if there is none to unwrap.</summary>
    public static TextEdit? Unwrap(string text)
    {
        var sig = SqlTokenizer.Tokenize(text).Where(t => !t.IsTrivia).ToList();
        var call = sig.FindIndex(t => t.IsName && t.Name.Equals("sp_executesql", StringComparison.OrdinalIgnoreCase));
        if (call < 0) return null;
        var exec = call - 1;
        while (exec >= 1 && sig[exec].Kind == TokenKind.Dot && sig[exec - 1].IsName) exec -= 2; // sys.sp_executesql, master.sys.sp_executesql
        if (exec < 0 || !(sig[exec].IsKeyword("EXEC") || sig[exec].IsKeyword("EXECUTE"))) return null;

        var args = Arguments(sig, call + 1, out var end);
        if (args.Count == 0 || args[0].Count != 1 || args[0][0].Kind != TokenKind.String) return null;
        var statement = Unquote(args[0][0].Text);
        List<(string Name, string Type, bool Output)> declared = args.Count > 1 && args[1].Count == 1 && args[1][0].Kind == TokenKind.String ? Declarations(Unquote(args[1][0].Text)) : new();

        // The values: by name (@id = 5) or by position.
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 2; i < args.Count; i++)
        {
            var arg = args[i].Where(t => !IsOutput(t)).ToList();
            if (arg.Count == 0) continue;
            if (arg.Count >= 3 && arg[0].Kind == TokenKind.Variable && arg[1].Kind == TokenKind.Operator && arg[1].Text == "=")
            {
                values[arg[0].Text] = Slice(text, arg, 2);
            }
            else if (i - 2 < declared.Count)
            {
                values[declared[i - 2].Name] = Slice(text, arg, 0);
            }
        }

        var nl = text.Contains("\r\n") ? "\r\n" : "\n";
        var sb = new StringBuilder();
        foreach (var (name, type, output) in declared)
        {
            sb.Append("DECLARE ").Append(name).Append(' ').Append(type);
            // An OUTPUT parameter receives a value: its argument names the caller's variable, not a value to start from.
            if (!output && values.TryGetValue(name, out var value)) sb.Append(" = ").Append(value);
            sb.Append(';').Append(nl);
        }

        if (declared.Count > 0) sb.Append(nl);
        var semicolon = end < sig.Count && sig[end].Kind == TokenKind.Semicolon;
        sb.Append(statement.Trim());
        if (semicolon && !statement.TrimEnd().EndsWith(";", StringComparison.Ordinal)) sb.Append(';');
        var stop = semicolon ? sig[end].End : sig[end - 1].End;
        return new TextEdit(sig[exec].Start, stop - sig[exec].Start, sb.ToString(), sig[exec].Start, 0, "sp_executesql unwrapped");
    }

    /// <summary>The comma-separated arguments from <paramref name="start"/> to the end of the statement.</summary>
    private static List<List<Token>> Arguments(List<Token> sig, int start, out int end)
    {
        var args = new List<List<Token>> { new() };
        end = start;
        for (var depth = 0; end < sig.Count; end++)
        {
            var t = sig[end];
            if (t.Kind == TokenKind.Semicolon && depth == 0) break;
            if (depth == 0 && t.Kind == TokenKind.Keyword && !(IsOutput(t) || t.IsKeyword("NULL") || t.IsKeyword("DEFAULT")) &&
                args[args.Count - 1].Count == 0 && args.Count > 1)
            {
                break; // the next statement
            }

            if (depth == 0 && t.Kind == TokenKind.Comma)
            {
                args.Add(new List<Token>());
                continue;
            }

            if (t.Kind == TokenKind.OpenParen) depth++;
            else if (t.Kind == TokenKind.CloseParen) depth--;
            // A value is one token or a parenthesized expression; a second token at depth 0 that is not part of one ends the call.
            var current = args[args.Count - 1];
            if (depth == 0 && current.Count > 0 && t.Kind == TokenKind.Keyword && !IsOutput(t) && current.Last().Kind != TokenKind.Operator) break;
            current.Add(t);
        }

        if (args[args.Count - 1].Count == 0) args.RemoveAt(args.Count - 1);
        return args;
    }

    /// <summary>"@id INT, @total DECIMAL(18, 2) OUTPUT" → (name, type, output) each.</summary>
    private static List<(string Name, string Type, bool Output)> Declarations(string text)
    {
        var result = new List<(string, string, bool)>();
        var tokens = SqlTokenizer.Tokenize(text).Where(t => !t.IsTrivia).ToList();
        var item = new List<Token>();
        void Flush()
        {
            if (item.Count >= 2 && item[0].Kind == TokenKind.Variable)
            {
                var output = item.Any(IsOutput);
                var typeTokens = item.Skip(1).Where(t => !(IsOutput(t) || t.Text.Equals("READONLY", StringComparison.OrdinalIgnoreCase))).ToList();
                // A default ("= 5") is not part of the type.
                var eq = typeTokens.FindIndex(t => t.Kind == TokenKind.Operator && t.Text == "=");
                if (eq >= 0) typeTokens = typeTokens.Take(eq).ToList();
                result.Add((item[0].Text, string.Concat(typeTokens.Select(t => t.Kind == TokenKind.Comma ? ", " : t.Text)).ToUpperInvariant(), output));
            }

            item.Clear();
        }

        for (int i = 0, depth = 0; i < tokens.Count; i++)
        {
            if (tokens[i].Kind == TokenKind.OpenParen) depth++;
            else if (tokens[i].Kind == TokenKind.CloseParen) depth--;
            if (depth == 0 && tokens[i].Kind == TokenKind.Comma) Flush();
            else item.Add(tokens[i]);
        }

        Flush();
        return result;
    }

    /// <summary>OUTPUT and OUT are not reserved words, so the tokenizer reads them as names.</summary>
    private static bool IsOutput(Token t) => t.Text.Equals("OUTPUT", StringComparison.OrdinalIgnoreCase) || t.Text.Equals("OUT", StringComparison.OrdinalIgnoreCase);

    private static string Slice(string text, List<Token> tokens, int from) =>
        from >= tokens.Count ? "" : text.Substring(tokens[from].Start, tokens[tokens.Count - 1].End - tokens[from].Start);

    /// <summary>N'it''s' → it's.</summary>
    private static string Unquote(string literal)
    {
        var body = literal.StartsWith("N", StringComparison.OrdinalIgnoreCase) ? literal.Substring(1) : literal;
        if (body.Length >= 2 && body[0] == '\'' && body[body.Length - 1] == '\'') body = body.Substring(1, body.Length - 2);
        return body.Replace("''", "'");
    }
}
