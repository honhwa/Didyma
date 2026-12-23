using System;
using System.Text;

namespace Didyma.Core.Assistant;

/// <summary>
/// Hides the data values written into code. Unlike the tokenizer, which serves an editor and ends some strings at the line's
/// end, it reads strings as SQL Server does, and where it cannot tell it hides too much rather than too little.
/// </summary>
public static class CodeMask
{
    private const string Hidden = "'…'";

    /// <summary>
    /// <paramref name="code"/> with every string, "…" ones included, read '…', and each comment hidden from its first quote on:
    /// an apostrophe in prose cannot be told from an opening quote. Line breaks stay, so line numbers do too.
    /// </summary>
    public static string Strings(string code)
    {
        var masked = new StringBuilder(code.Length);
        var i = 0;
        while (i < code.Length)
        {
            var start = i;
            if (code[i] is '\'' or '"')
            {
                i = Closing(code, i, code[i]);
                Hide(masked, code, start, i < 0 ? code.Length : i);
                if (i < 0) break;
            }
            else if (code[i] == '[' && Closing(code, i, ']') is > 0 and var end)
            {
                i = end;
                masked.Append(code, start, i - start);
            }
            else if (IsAt(code, i, "--") || IsAt(code, i, "/*"))
            {
                i = code[i] == '-' ? LineEnd(code, i) : CommentEnd(code, i);
                var quote = code.IndexOfAny(new[] { '\'', '"' }, start, i - start);
                masked.Append(code, start, (quote < 0 ? i : quote) - start);
                if (quote >= 0) Hide(masked, code, quote, i);
            }
            else
            {
                masked.Append(code[i++]);
            }
        }

        return masked.ToString();
    }

    private static void Hide(StringBuilder masked, string code, int start, int end)
    {
        masked.Append(Hidden);
        for (var i = start; i < end; i++)
        {
            if (code[i] == '\n') masked.Append('\n');
        }
    }

    /// <summary>Just after the <paramref name="close"/> that ends what opens at <paramref name="start"/>, a doubled one being part of it; -1 without one.</summary>
    private static int Closing(string code, int start, char close)
    {
        for (var i = start + 1; i < code.Length; i++)
        {
            if (code[i] != close) continue;
            if (i + 1 == code.Length || code[i + 1] != close) return i + 1;
            i++;
        }

        return -1;
    }

    private static int LineEnd(string code, int start) => code.IndexOf('\n', start) is >= 0 and var end ? end : code.Length;

    /// <summary>Just after a block comment, with those nested in it.</summary>
    private static int CommentEnd(string code, int start)
    {
        var depth = 0;
        for (var i = start; i < code.Length - 1; i++)
        {
            if (IsAt(code, i, "/*")) depth++;
            else if (IsAt(code, i, "*/")) depth--;
            else continue;
            i++;
            if (depth == 0) return i + 1;
        }

        return code.Length;
    }

    private static bool IsAt(string code, int i, string text) => string.CompareOrdinal(code, i, text, 0, text.Length) == 0;
}
