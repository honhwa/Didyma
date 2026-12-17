using System;
using System.Collections.Generic;
using System.Linq;
using Didyma.Core.Parsing;

namespace Didyma.Core.Navigation;

/// <summary>A range of the text, End exclusive.</summary>
public readonly record struct TextSpan(int Start, int End)
{
    public int Length => End - Start;

    /// <summary>True when the position is in the span or just after it, where the caret sits after typing it.</summary>
    public bool Touches(int position) => Start <= position && position <= End;
}

/// <summary>Batch and token lookups shared by the editor features.</summary>
internal static class ScriptTokens
{
    /// <summary>The significant tokens of each batch; GO alone at the start of a line separates batches.</summary>
    public static List<List<Token>> Batches(IReadOnlyList<Token> all)
    {
        var batches = new List<List<Token>> { new() };
        for (var i = 0; i < all.Count; i++)
        {
            if (IsBatchSeparator(all, i)) batches.Add(new List<Token>());
            else if (!all[i].IsTrivia) batches[batches.Count - 1].Add(all[i]);
        }

        return batches;
    }

    /// <summary>The significant tokens of the batch holding <paramref name="position"/>.</summary>
    public static List<Token> BatchAt(IReadOnlyList<Token> all, int position)
    {
        var batches = Batches(all);
        return batches.FirstOrDefault(b => b.Count > 0 && position <= b[b.Count - 1].End) ?? batches[batches.Count - 1];
    }

    /// <summary>The name or variable at the caret: the one it is in, else the one it just follows.</summary>
    public static int NameAt(List<Token> sig, int caret)
    {
        var after = -1;
        for (var i = 0; i < sig.Count; i++)
        {
            var t = sig[i];
            if (!(t.IsName || t.Kind == TokenKind.Variable)) continue;
            if (t.Start <= caret && caret < t.End) return i;
            if (t.End == caret) after = i;
        }

        return after;
    }

    /// <summary>The token closing the parenthesis at <paramref name="open"/>, or the last token when it is never closed.</summary>
    public static int Matching(List<Token> sig, int open)
    {
        for (int i = open, depth = 0; i < sig.Count; i++)
        {
            if (sig[i].Kind == TokenKind.OpenParen) depth++;
            else if (sig[i].Kind == TokenKind.CloseParen && --depth == 0) return i;
        }

        return sig.Count - 1;
    }

    public static bool Is(Token t, string word) => string.Equals(t.Text, word, StringComparison.OrdinalIgnoreCase);

    private static bool IsBatchSeparator(IReadOnlyList<Token> all, int i)
    {
        if (!all[i].IsKeyword("GO")) return false;
        if (i == 0) return true;
        var previous = all[i - 1];
        return previous.Kind == TokenKind.Whitespace && previous.Text.IndexOfAny(new[] { '\n', '\r' }) >= 0;
    }
}
