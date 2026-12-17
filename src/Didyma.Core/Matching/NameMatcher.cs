using System;
using System.Collections.Generic;

namespace Didyma.Core.Matching;

/// <summary>
/// Scores how well typed text matches a name, case-insensitively. Best to worst: exact, prefix,
/// every word's initial ("WWIS" → WideWorldImportersSales), word prefixes from the first word
/// ("WidWor"), word prefixes skipping a word, word prefixes from a later word ("Size" →
/// ProductVariant), substring, letters in order ("wwis" → wwecomimportsales). Within a
/// class the shorter name wins. 0 means no match.
/// </summary>
public static class NameMatcher
{
    private const int Exact = 10, Prefix = 9, AllInitials = 8, WordPrefixes = 7, WordPrefixesSkipping = 6,
        LaterWordPrefixes = 5, Substring = 4, InOrder = 2, Anything = 1;

    public static int Score(string typed, string candidate)
    {
        // Nothing typed: every item matches equally, so the list keeps the order it was built in.
        if (typed.Length == 0) return Anything;
        var matchClass = Classify(typed, candidate);
        return matchClass == 0 ? 0 : matchClass * 1000 - Math.Min(candidate.Length, 999);
    }

    private static int Classify(string typed, string candidate)
    {
        if (typed.Length == 0) return Anything;
        if (string.Equals(typed, candidate, StringComparison.OrdinalIgnoreCase)) return Exact;
        if (candidate.StartsWith(typed, StringComparison.OrdinalIgnoreCase)) return Prefix;

        var words = NameWords.Split(candidate);
        if (words.Count > 1 && typed.Length == words.Count && InitialsEqual(typed, words)) return AllInitials;
        if (MatchWords(typed, 0, words, 0, allowSkip: false)) return WordPrefixes;
        if (MatchWords(typed, 0, words, 0, allowSkip: true)) return WordPrefixesSkipping;
        for (var first = 1; first < words.Count; first++)
        {
            if (MatchWords(typed, 0, words, first, allowSkip: true)) return LaterWordPrefixes;
        }

        if (candidate.IndexOf(typed, StringComparison.OrdinalIgnoreCase) >= 0) return Substring;
        if (typed.Length >= 2 && LettersInOrder(typed, candidate)) return InOrder;
        return 0;
    }

    private static bool InitialsEqual(string typed, IReadOnlyList<string> words)
    {
        for (var i = 0; i < words.Count; i++)
        {
            if (char.ToUpperInvariant(typed[i]) != char.ToUpperInvariant(words[i][0])) return false;
        }

        return true;
    }

    /// <summary>
    /// Can typed[ti..] be cut into pieces that are prefixes of successive words, starting at
    /// words[wi]? With allowSkip, words may be passed over. Names are short, so backtracking is cheap.
    /// </summary>
    private static bool MatchWords(string typed, int ti, IReadOnlyList<string> words, int wi, bool allowSkip)
    {
        if (ti == typed.Length) return true;
        var last = allowSkip ? words.Count - 1 : Math.Min(wi, words.Count - 1);
        for (var w = wi; w <= last; w++)
        {
            var word = words[w];
            for (var length = Math.Min(word.Length, typed.Length - ti); length >= 1; length--)
            {
                if (string.Compare(typed, ti, word, 0, length, StringComparison.OrdinalIgnoreCase) == 0 &&
                    MatchWords(typed, ti + length, words, w + 1, allowSkip))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// The characters of <paramref name="candidate"/> that <paramref name="typed"/> matched, for
    /// highlighting in the list: the prefix, the word starts of an initials match (K·P·A·P), the
    /// substring, or the letters in order. Empty when nothing matches.
    /// </summary>
    public static IReadOnlyList<(int Start, int Length)> Highlights(string typed, string candidate)
    {
        var spans = new List<(int Start, int Length)>();
        if (typed.Length == 0) return spans;
        if (candidate.StartsWith(typed, StringComparison.OrdinalIgnoreCase))
        {
            spans.Add((0, typed.Length));
            return spans;
        }

        var words = NameWords.Spans(candidate);
        for (var first = 0; first < words.Count; first++)
        {
            if (RecordWords(typed, 0, candidate, words, first, spans)) return spans;
        }

        var index = candidate.IndexOf(typed, StringComparison.OrdinalIgnoreCase);
        if (index >= 0)
        {
            spans.Add((index, typed.Length));
            return spans;
        }

        var c = 0;
        foreach (var ch in typed)
        {
            while (c < candidate.Length && char.ToUpperInvariant(candidate[c]) != char.ToUpperInvariant(ch)) c++;
            if (c == candidate.Length) return new List<(int, int)>();
            spans.Add((c++, 1));
        }

        return spans;
    }

    /// <summary><see cref="MatchWords"/> with skipping, recording the matched word prefixes.</summary>
    private static bool RecordWords(string typed, int ti, string candidate, IReadOnlyList<(int Start, int Length)> words, int wi, List<(int, int)> spans)
    {
        if (ti == typed.Length) return true;
        for (var w = wi; w < words.Count; w++)
        {
            for (var length = Math.Min(words[w].Length, typed.Length - ti); length >= 1; length--)
            {
                if (string.Compare(typed, ti, candidate, words[w].Start, length, StringComparison.OrdinalIgnoreCase) != 0) continue;
                spans.Add((words[w].Start, length));
                if (RecordWords(typed, ti + length, candidate, words, w + 1, spans)) return true;
                spans.RemoveAt(spans.Count - 1);
            }
        }

        return false;
    }

    private static bool LettersInOrder(string typed, string candidate)
    {
        var c = 0;
        foreach (var ch in typed)
        {
            var upper = char.ToUpperInvariant(ch);
            while (c < candidate.Length && char.ToUpperInvariant(candidate[c]) != upper) c++;
            if (c == candidate.Length) return false;
            c++;
        }

        return true;
    }
}
