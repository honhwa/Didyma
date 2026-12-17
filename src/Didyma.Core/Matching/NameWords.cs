using System.Collections.Generic;
using System.Linq;

namespace Didyma.Core.Matching;

/// <summary>Splits an object name into the words a person reads in it.</summary>
public static class NameWords
{
    public static IReadOnlyList<string> Split(string name) => Spans(name).Select(s => name.Substring(s.Start, s.Length)).ToList();

    /// <summary>
    /// Word breaks: lower to upper ("productSize"), the last capital of an acronym before a
    /// lower-case letter ("XYEcom" → XY, Ecom), letters to digits, and _ - space . #.
    /// </summary>
    public static IReadOnlyList<(int Start, int Length)> Spans(string name)
    {
        var words = new List<(int, int)>();
        var start = -1;
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (!char.IsLetterOrDigit(c))
            {
                Flush(ref start, i, words);
                continue;
            }

            if (start < 0)
            {
                start = i;
                continue;
            }

            var previous = name[i - 1];
            var next = i + 1 < name.Length ? name[i + 1] : '\0';
            var breaks =
                (char.IsLower(previous) && char.IsUpper(c)) ||
                (char.IsUpper(previous) && char.IsUpper(c) && char.IsLower(next)) ||
                (char.IsDigit(previous) != char.IsDigit(c));
            if (breaks)
            {
                Flush(ref start, i, words);
                start = i;
            }
        }

        Flush(ref start, name.Length, words);
        return words;
    }

    private static void Flush(ref int start, int end, List<(int, int)> words)
    {
        if (start >= 0 && end > start)
        {
            words.Add((start, end - start));
        }

        start = -1;
    }
}
