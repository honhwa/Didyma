using System;
using System.Collections.Generic;
using System.Linq;
using Didyma.Core.Parsing;

namespace Didyma.Core.Navigation;

/// <summary>Every use, in the same batch, of the name or @variable at the caret.</summary>
public static class Occurrences
{
    /// <summary>Empty unless the name is used at least twice: one highlight on its own is only noise.</summary>
    public static IReadOnlyList<TextSpan> Find(string text, int caret)
    {
        var sig = ScriptTokens.BatchAt(SqlTokenizer.Tokenize(text), caret);
        var at = ScriptTokens.NameAt(sig, caret);
        if (at < 0) return Array.Empty<TextSpan>();

        var target = sig[at];
        var spans = sig.Where(t => target.Kind == TokenKind.Variable
                ? t.Kind == TokenKind.Variable && Same(t.Text, target.Text)
                : t.IsName && Same(t.Name, target.Name))
            .Select(t => new TextSpan(t.Start, t.End))
            .ToList();
        return spans.Count > 1 ? spans : Array.Empty<TextSpan>();
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
