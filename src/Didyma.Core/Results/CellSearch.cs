using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace Didyma.Core.Results;

/// <summary>What Find in grid looks for in a cell's text: plain text or a regex, optionally case-sensitive and whole-word.</summary>
public sealed class CellMatcher
{
    // A pathological regex must not hang the search: a cell that takes longer counts as no match.
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(200);

    private readonly string _plain = "";
    private readonly StringComparison _comparison;
    private readonly Regex? _regex;

    /// <exception cref="ArgumentException"><paramref name="pattern"/> is not a valid regular expression.</exception>
    public CellMatcher(string pattern, bool matchCase = false, bool wholeWord = false, bool regex = false)
    {
        if (!regex && !wholeWord)
        {
            _plain = pattern;
            _comparison = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            return;
        }

        var body = regex ? pattern : Regex.Escape(pattern);
        // Lookarounds rather than \b, so a pattern that starts or ends with a symbol (@id, a.b) still works.
        if (wholeWord) body = @"(?<!\w)(?:" + body + @")(?!\w)";
        _regex = new Regex(body, RegexOptions.CultureInvariant | (matchCase ? RegexOptions.None : RegexOptions.IgnoreCase), RegexTimeout);
    }

    public bool IsMatch(string? text)
    {
        if (text is null) return false;
        if (_regex is null) return text.IndexOf(_plain, _comparison) >= 0;
        try
        {
            return _regex.IsMatch(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }
}

/// <summary>One grid to search: its row count, the storage columns to read in display order, and how to read a cell.</summary>
public sealed record SearchGrid(long Rows, IReadOnlyList<int> Columns, Func<long, int, string?> Cell);

/// <summary>A matching cell: the index of its grid in the searched list, its row, and its position in that grid's Columns.</summary>
public readonly record struct CellHit(int Grid, long Row, int Column) : IComparable<CellHit>
{
    /// <summary>Reading order: grid by grid, row by row, left to right.</summary>
    public int CompareTo(CellHit other) =>
        Grid != other.Grid ? Grid.CompareTo(other.Grid) : Row != other.Row ? Row.CompareTo(other.Row) : Column.CompareTo(other.Column);
}

/// <param name="Done">Share of the cells read, 0 to 1.</param>
/// <param name="FirstFromStart">The first hit at or after the start cell, once found, so it can be shown before the search ends.</param>
public sealed record SearchProgress(double Done, int Hits, CellHit? FirstFromStart);

/// <summary>Finds every matching cell of a set of grids, in reading order, off the UI thread.</summary>
public static class CellSearch
{
    /// <summary>Hits beyond this are not collected; the result says it was capped.</summary>
    public const int MaxHits = 10_000;

    private const int ReportEvery = 20_000;

    /// <param name="start">Where the user is: the first hit at or after it is reported as soon as it is found.</param>
    public static (IReadOnlyList<CellHit> Hits, bool Capped) Find(
        IReadOnlyList<SearchGrid> grids, CellMatcher matcher, CellHit start, IProgress<SearchProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var total = Math.Max(1, grids.Sum(g => g.Rows * g.Columns.Count));
        var hits = new List<CellHit>();
        CellHit? first = null;
        long read = 0;
        for (var g = 0; g < grids.Count; g++)
        {
            var grid = grids[g];
            for (long row = 0; row < grid.Rows; row++)
            {
                for (var c = 0; c < grid.Columns.Count; c++)
                {
                    if (++read % ReportEvery == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        progress?.Report(new SearchProgress((double)read / total, hits.Count, first));
                    }

                    if (!matcher.IsMatch(grid.Cell(row, grid.Columns[c]))) continue;
                    if (hits.Count == MaxHits) return (hits, true);

                    var hit = new CellHit(g, row, c);
                    hits.Add(hit);
                    if (first is null && hit.CompareTo(start) >= 0)
                    {
                        first = hit;
                        progress?.Report(new SearchProgress((double)read / total, hits.Count, first));
                    }
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return (hits, false);
    }
}
