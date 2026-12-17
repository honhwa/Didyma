using System;
using System.Collections.Generic;
using Didyma.Core.Parsing;

namespace Didyma.Core.Navigation;

/// <param name="Start">Where the --region comment starts.</param>
/// <param name="End">Where the matching --endregion comment ends.</param>
/// <param name="Name">The text after --region; empty when none was written.</param>
public sealed record NamedRegion(int Start, int End, string Name);

/// <summary>"--region name" … "--endregion" line comments, nested as written; an unmatched marker is ignored.</summary>
public static class NamedRegions
{
    public static IReadOnlyList<NamedRegion> Find(string text)
    {
        var regions = new List<NamedRegion>();
        var open = new Stack<(int Start, string Name)>();
        foreach (var t in SqlTokenizer.Tokenize(text))
        {
            if (t.Kind != TokenKind.Comment || !t.Text.StartsWith("--", StringComparison.Ordinal)) continue;
            var body = t.Text.Substring(2);
            if (Marker(body, "region")) open.Push((t.Start, body.Substring("region".Length).Trim()));
            else if (Marker(body, "endregion") && open.Count > 0)
            {
                var (start, name) = open.Pop();
                regions.Add(new NamedRegion(start, t.End, name));
            }
        }

        return regions;
    }

    /// <summary>The word right after "--", alone or followed by a space: "--region Totals", not "--regional".</summary>
    private static bool Marker(string body, string word) =>
        body.StartsWith(word, StringComparison.OrdinalIgnoreCase) && (body.Length == word.Length || char.IsWhiteSpace(body[word.Length]));
}
