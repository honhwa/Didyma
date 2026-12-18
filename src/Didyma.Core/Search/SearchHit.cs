using System.Collections.Generic;

namespace Didyma.Core.Search;

/// <summary>One matched object for a search: one row per object per match kind ("Name", "Code" or "Column").</summary>
/// <param name="Object">The matched object.</param>
/// <param name="MatchKind">"Name" (or "Column" for a <see cref="CodeKind.Column"/>) or "Code".</param>
/// <param name="HitCount">How many matches were found in the matched field.</param>
/// <param name="FirstLine">The 1-based line of the first match.</param>
/// <param name="Detail">The trimmed first matching line, at most 200 characters, centred on the first match.</param>
/// <param name="Positions">Match offsets (and lengths) in the whole matched field (Name or Definition), for highlighting.</param>
public sealed record SearchHit(
    CodeObject Object,
    string MatchKind,
    int HitCount,
    int FirstLine,
    string Detail,
    IReadOnlyList<(int Start, int Length)> Positions);

/// <summary>The outcome of a <see cref="CodeSearch.Find"/> call.</summary>
/// <param name="Hits">Matches, already ordered and capped per <see cref="SearchQuery.PerDatabaseLimit"/>.</param>
/// <param name="TruncatedPerDatabase">How many further hits were hidden by the per-database cap, per database.</param>
/// <param name="Error">Set instead of producing <paramref name="Hits"/> when the pattern is invalid or timed out.</param>
public sealed record SearchResult(
    IReadOnlyList<SearchHit> Hits,
    IReadOnlyDictionary<string, int> TruncatedPerDatabase,
    string? Error);
