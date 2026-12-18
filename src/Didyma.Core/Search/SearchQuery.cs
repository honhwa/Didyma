using System.Collections.Generic;

namespace Didyma.Core.Search;

/// <summary>How <see cref="SearchQuery.Text"/> is interpreted.</summary>
public enum PatternMode
{
    Plain,
    Wildcards,
    Regex,
}

/// <summary>Which text a <see cref="SearchQuery"/> matches against.</summary>
public enum MatchOn
{
    Name,
    Code,
    Both,
}

/// <summary>A code search request.</summary>
/// <param name="Text">The text, wildcard pattern or regular expression to find.</param>
/// <param name="Mode">How <paramref name="Text"/> is interpreted.</param>
/// <param name="WholeWord">When true, a match must not be preceded or followed by a letter, digit, <c>_</c>, <c>@</c>, <c>#</c> or <c>$</c>.</param>
/// <param name="MatchOn">Whether to search names (and column names), code (and job step commands), or both.</param>
/// <param name="Kinds">Restrict to these kinds; null for every kind.</param>
/// <param name="Databases">Restrict to these databases; null for every database.</param>
/// <param name="PerDatabaseLimit">Caps hits kept per database; 0 means no cap.</param>
public sealed record SearchQuery(
    string Text,
    PatternMode Mode,
    bool WholeWord,
    MatchOn MatchOn,
    IReadOnlyCollection<CodeKind>? Kinds,
    IReadOnlyCollection<string>? Databases,
    int PerDatabaseLimit);
