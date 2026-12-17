using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Didyma.Core.Results;
using Xunit;

namespace Didyma.Core.Tests.Results;

public sealed class CellSearchTests
{
    [Theory]
    [InlineData("order", false, false, false, "Sales Order 7", true)]
    [InlineData("order", true, false, false, "Sales Order 7", false)]
    [InlineData("Order", true, false, false, "Sales Order 7", true)]
    [InlineData("order", false, true, false, "Orders", false)]
    [InlineData("order", false, true, false, "the order.", true)]
    [InlineData("@id", false, true, false, "WHERE x = @id;", true)]
    [InlineData("@id", false, true, false, "WHERE x = @idx", false)]
    [InlineData(@"^\d{3}-\d{4}$", false, false, true, "555-1234", true)]
    [InlineData(@"^\d{3}-\d{4}$", false, false, true, "x555-1234", false)]
    [InlineData("a|b", false, true, true, "x b y", true)]
    [InlineData("a.b", false, false, false, "axb", false)]
    [InlineData("NULL", false, false, false, "NULL", true)]
    public void Matches_text_case_whole_words_and_regexes(string pattern, bool matchCase, bool wholeWord, bool regex, string text, bool matches)
    {
        Assert.Equal(matches, new CellMatcher(pattern, matchCase, wholeWord, regex).IsMatch(text));
    }

    [Fact]
    public void A_bad_regex_is_reported_when_the_matcher_is_made()
    {
        Assert.ThrowsAny<ArgumentException>(() => new CellMatcher("(unclosed", regex: true));
    }

    [Fact]
    public void Null_cells_never_match()
    {
        Assert.False(new CellMatcher("").IsMatch(null));
    }

    [Fact]
    public void Hits_come_grid_by_grid_row_by_row_in_display_order()
    {
        var first = Grid(new[] { new[] { "a", "x", "a" }, new[] { "x", "a", "x" } }, columns: new[] { 3, 1, 2 });
        var second = Grid(new[] { new[] { "a" } });

        var (hits, capped) = CellSearch.Find(new[] { first, second }, new CellMatcher("a"), default);

        Assert.False(capped);
        // Row 0 shows storage columns 3, 1, 2 ("a", "a", "x"); row 1 shows "x", "x", "a".
        Assert.Equal(new[] { new CellHit(0, 0, 0), new CellHit(0, 0, 1), new CellHit(0, 1, 2), new CellHit(1, 0, 0) }, hits);
    }

    [Fact]
    public void The_first_hit_from_the_start_cell_is_reported_before_the_search_ends()
    {
        var rows = Enumerable.Range(0, 100).Select(i => new[] { i % 10 == 0 ? "hit" : "miss" }).ToArray();
        var reports = new List<SearchProgress>();

        CellSearch.Find(new[] { Grid(rows) }, new CellMatcher("hit"), new CellHit(0, 35, 0), new SyncProgress(reports.Add));

        Assert.Equal(new CellHit(0, 40, 0), Assert.Single(reports).FirstFromStart);
    }

    [Fact]
    public void Collecting_stops_at_the_cap_and_says_so()
    {
        var rows = Enumerable.Range(0, CellSearch.MaxHits + 5).Select(_ => new[] { "same" }).ToArray();

        var (hits, capped) = CellSearch.Find(new[] { Grid(rows) }, new CellMatcher("same"), default);

        Assert.True(capped);
        Assert.Equal(CellSearch.MaxHits, hits.Count);
    }

    [Fact]
    public void A_cancelled_search_throws()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Assert.Throws<OperationCanceledException>(() => CellSearch.Find(new[] { Grid(new[] { new[] { "a" } }) }, new CellMatcher("a"), default, cancellationToken: cancelled.Token));
    }

    /// <summary>A grid whose storage column i + 1 holds rows[r][i] (column 0 is the row number); shown in <paramref name="columns"/> order.</summary>
    private static SearchGrid Grid(string[][] rows, int[]? columns = null) =>
        new(rows.Length, columns ?? Enumerable.Range(1, rows[0].Length).ToArray(), (row, column) => rows[row][column - 1]);

    /// <summary>Reports at once, unlike Progress&lt;T&gt;, which posts to a synchronization context.</summary>
    private sealed class SyncProgress(Action<SearchProgress> report) : IProgress<SearchProgress>
    {
        public void Report(SearchProgress value) => report(value);
    }
}
