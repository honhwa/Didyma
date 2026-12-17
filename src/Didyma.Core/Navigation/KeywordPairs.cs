using System.Collections.Generic;
using Didyma.Core.Parsing;

namespace Didyma.Core.Navigation;

/// <summary>BEGIN … END, BEGIN TRY … END TRY, BEGIN CATCH … END CATCH or CASE … END.</summary>
public sealed record KeywordPair(TextSpan Open, TextSpan Close)
{
    /// <summary>Where the jump from the keyword at the caret lands: the start of the other one.</summary>
    public int PartnerOf(int caret) => Open.Touches(caret) ? Close.Start : Open.Start;
}

public static class KeywordPairs
{
    /// <summary>The innermost pair with a keyword at the caret; null when the caret is on neither.</summary>
    public static KeywordPair? At(string text, int caret)
    {
        var sig = ScriptTokens.BatchAt(SqlTokenizer.Tokenize(text), caret);
        // Pairs come out innermost first, so "END END" picks the one the caret is on.
        foreach (var pair in All(sig))
        {
            if (pair.Open.Touches(caret) || pair.Close.Touches(caret)) return pair;
        }

        return null;
    }

    private static List<KeywordPair> All(List<Token> sig)
    {
        // Word: the opener was BEGIN TRY or BEGIN CATCH, so its END takes TRY or CATCH too.
        var open = new Stack<(TextSpan Span, bool Word)>();
        var pairs = new List<KeywordPair>();
        for (var i = 0; i < sig.Count; i++)
        {
            if (sig[i].IsKeyword("CASE"))
            {
                open.Push((new TextSpan(sig[i].Start, sig[i].End), false));
            }
            else if (IsBlockBegin(sig, i))
            {
                open.Push((WithTryOrCatch(sig, i), IsTryOrCatch(sig, i + 1)));
            }
            else if (IsBlockEnd(sig, i) && open.Count > 0)
            {
                var (span, word) = open.Pop();
                pairs.Add(new KeywordPair(span, word ? WithTryOrCatch(sig, i) : new TextSpan(sig[i].Start, sig[i].End)));
            }
        }

        return pairs;
    }

    /// <summary>BEGIN that opens a block: not BEGIN TRAN, BEGIN DISTRIBUTED TRAN or BEGIN DIALOG.</summary>
    internal static bool IsBlockBegin(List<Token> sig, int i) =>
        sig[i].IsKeyword("BEGIN") &&
        !(i + 1 < sig.Count && (ScriptTokens.Is(sig[i + 1], "TRAN") || ScriptTokens.Is(sig[i + 1], "TRANSACTION") ||
                                ScriptTokens.Is(sig[i + 1], "DISTRIBUTED") || ScriptTokens.Is(sig[i + 1], "DIALOG") ||
                                ScriptTokens.Is(sig[i + 1], "CONVERSATION")));

    /// <summary>END that closes a block or CASE; END CONVERSATION is a statement of its own.</summary>
    internal static bool IsBlockEnd(List<Token> sig, int i) =>
        sig[i].IsKeyword("END") && !(i + 1 < sig.Count && ScriptTokens.Is(sig[i + 1], "CONVERSATION"));

    internal static bool IsTryOrCatch(List<Token> sig, int i) =>
        i < sig.Count && (ScriptTokens.Is(sig[i], "TRY") || ScriptTokens.Is(sig[i], "CATCH"));

    private static TextSpan WithTryOrCatch(List<Token> sig, int i) =>
        new(sig[i].Start, IsTryOrCatch(sig, i + 1) ? sig[i + 1].End : sig[i].End);
}
