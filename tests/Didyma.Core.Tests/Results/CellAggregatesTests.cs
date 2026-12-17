using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using Didyma.Core.Results;
using Xunit;

namespace Didyma.Core.Tests.Results;

public sealed class CellAggregatesTests
{
    private static readonly CultureInfo CommaDecimal = CultureInfo.GetCultureInfo("de-DE");
    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-US");

    private static CellAggregates Of(params string?[] cells) => Of(English, null, cells);

    private static CellAggregates Of(CultureInfo culture, string? sqlType, params string?[] cells) =>
        CellAggregates.Compute(cells.Select(c => (c, sqlType)), culture);

    [Fact]
    public void Nulls_are_counted_apart_and_left_out_of_everything_else()
    {
        var result = Of("1", null, "NULL", "2");

        Assert.Equal(2, result.Count);
        Assert.Equal(2, result.NullCount);
        Assert.Equal(2, result.Distinct);
        Assert.Equal(3m, result.Sum);
        Assert.Equal(1.5m, result.Average);
    }

    [Fact]
    public void Text_cells_count_but_only_numbers_add_up()
    {
        var result = Of("10", "abc", "20", "abc");

        Assert.Equal(4, result.Count);
        Assert.Equal(3, result.Distinct);
        Assert.Equal(2, result.NumericCount);
        Assert.Equal(30m, result.Sum);
        Assert.Equal(15m, result.Average);
        Assert.Equal(10m, result.Min);
        Assert.Equal(20m, result.Max);
        Assert.Null(result.MinDate);
    }

    [Fact]
    public void Only_text_has_no_number_aggregates()
    {
        var result = Of("a", "b");

        Assert.Equal(0, result.NumericCount);
        Assert.Null(result.Sum);
        Assert.Null(result.Average);
        Assert.Null(result.Min);
    }

    [Fact]
    public void Dot_decimals_always_parse_and_comma_decimals_follow_the_culture()
    {
        Assert.Equal(4m, Of(CommaDecimal, null, "1.5", "2,5").Sum);
        Assert.Equal(1.5m, Of(English, null, "1.5", "2,5").Sum);
    }

    [Fact]
    public void A_thousands_separator_never_turns_a_decimal_comma_into_a_bigger_number()
    {
        Assert.Null(Of(English, null, "1,5").Sum);
        Assert.Null(Of(English, null, "1,234.56").Sum);
    }

    [Fact]
    public void Numeric_columns_read_the_grid_format_only()
    {
        var result = Of(CommaDecimal, "decimal(18,2)", "1234.50", "-0.25", "2,5");

        Assert.Equal(2, result.NumericCount);
        Assert.Equal(1234.25m, result.Sum);
        Assert.Equal(-0.25m, result.Min);
        Assert.Equal(1234.50m, result.Max);
    }

    [Fact]
    public void Dates_give_the_earliest_and_latest_cell_as_shown()
    {
        var result = Of(English, "datetime", "2024-01-02 10:00:00.000", "2023-12-31 23:59:59.997", "2024-01-02 09:59:59.999");

        Assert.Equal("2023-12-31 23:59:59.997", result.MinDate);
        Assert.Equal("2024-01-02 10:00:00.000", result.MaxDate);
        Assert.Equal(0, result.NumericCount);
        Assert.Equal(3, result.Count);
    }

    [Fact]
    public void Iso_dates_in_text_columns_are_dates_but_loose_text_is_not()
    {
        var result = Of(English, "varchar", "2024-05-01", "2023-05-01", "3/4");

        Assert.Equal("2023-05-01", result.MinDate);
        Assert.Equal("2024-05-01", result.MaxDate);
    }

    [Fact]
    public void Datetimeoffset_compares_the_instant()
    {
        var result = Of(English, "datetimeoffset", "2024-01-01 10:00:00.0000000 +03:00", "2024-01-01 08:00:00.0000000 +00:00");

        Assert.Equal("2024-01-01 10:00:00.0000000 +03:00", result.MinDate);
        Assert.Equal("2024-01-01 08:00:00.0000000 +00:00", result.MaxDate);
    }

    [Fact]
    public void Time_columns_compare_as_times()
    {
        var result = Of(English, "time", "10:00:00", "09:30:00.1234567", "23:00:00");

        Assert.Equal("09:30:00.1234567", result.MinDate);
        Assert.Equal("23:00:00", result.MaxDate);
    }

    [Fact]
    public void Guids_and_binary_are_text()
    {
        var result = Of("6F9619FF-8B86-D011-B42D-00C04FC964FF", "0x00FF");

        Assert.Equal(0, result.NumericCount);
        Assert.Null(result.MinDate);
        Assert.Equal(2, result.Distinct);
    }

    [Fact]
    public void An_overflowing_sum_is_left_empty_but_min_and_max_remain()
    {
        var result = Of("79228162514264337593543950335", "1");

        Assert.Null(result.Sum);
        Assert.Null(result.Average);
        Assert.Equal(1m, result.Min);
        Assert.Equal(decimal.MaxValue, result.Max);
    }

    [Fact]
    public void Reading_stops_at_the_cap()
    {
        var result = CellAggregates.Compute(Enumerable.Repeat(((string?)"1", (string?)null), CellAggregates.MaxCells + 5));

        Assert.True(result.Capped);
        Assert.Equal(CellAggregates.MaxCells, result.Count);
        Assert.Equal(CellAggregates.MaxCells, result.Sum);
        Assert.Equal(1, result.Distinct);
    }

    [Fact]
    public void Exactly_the_cap_is_not_capped()
    {
        var result = CellAggregates.Compute(Enumerable.Repeat(((string?)"1", (string?)null), CellAggregates.MaxCells));

        Assert.False(result.Capped);
        Assert.Equal(CellAggregates.MaxCells, result.Count);
    }

    [Fact]
    public void A_cancelled_selection_throws()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Assert.Throws<OperationCanceledException>(() => CellAggregates.Compute(new[] { ((string?)"1", (string?)null) }, cancellationToken: cancelled.Token));
    }

    [Theory]
    [InlineData("274", "274")]
    [InlineData("-1.50", "-1.5")]
    [InlineData("91.33333333333333333", "91.333333")]
    [InlineData("0.0000004", "0")]
    public void Numbers_show_invariant_with_at_most_six_decimals(string value, string shown)
    {
        Assert.Equal(shown, CellAggregates.Format(decimal.Parse(value, CultureInfo.InvariantCulture)));
    }

    [Theory]
    [InlineData("91.33333", 2, "91.33")]
    [InlineData("10.50", 2, "10.5")]
    [InlineData("2.5", 0, "3")]
    [InlineData("3.5", 0, "4")]
    [InlineData("1234.5", 0, "1235")]
    public void Numbers_show_the_chosen_number_of_decimals_at_most(string value, int decimals, string shown)
    {
        Assert.Equal(shown, CellAggregates.Format(decimal.Parse(value, CultureInfo.InvariantCulture), decimals));
    }
}
