using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;

namespace Didyma.Core.Results;

/// <summary>
/// SUM, AVG, MIN, MAX, COUNT and DISTINCT over grid cells as SSMS shows them: text, with "NULL"
/// (or null) for NULL. Numbers and dates are told apart by the column's SQL type when it is known,
/// otherwise by the text itself, so numbers stored as text still add up.
/// </summary>
public sealed class CellAggregates
{
    /// <summary>Cells beyond this are not read; <see cref="Capped"/> says so.</summary>
    public const int MaxCells = 1_000_000;

    private static readonly HashSet<string> NumericTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "bigint", "int", "smallint", "tinyint", "bit", "decimal", "numeric", "money", "smallmoney", "float", "real",
    };

    private static readonly HashSet<string> DateTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "date", "datetime", "datetime2", "smalldatetime", "datetimeoffset", "time",
    };

    /// <summary>Non-NULL cells.</summary>
    public long Count { get; private set; }

    public long NullCount { get; private set; }

    /// <summary>Distinct non-NULL texts.</summary>
    public long Distinct { get; private set; }

    /// <summary>Cells that are numbers; Sum, Average, Min and Max are over these.</summary>
    public long NumericCount { get; private set; }

    /// <summary>Null when there are no numbers or the sum overflows.</summary>
    public decimal? Sum { get; private set; }

    public decimal? Average => NumericCount == 0 || Sum is null ? null : Sum / NumericCount;

    public decimal? Min { get; private set; }

    public decimal? Max { get; private set; }

    /// <summary>The earliest date or time cell, as its text.</summary>
    public string? MinDate { get; private set; }

    /// <summary>The latest date or time cell, as its text.</summary>
    public string? MaxDate { get; private set; }

    /// <summary>The selection had more than <see cref="MaxCells"/> cells; only the first were read.</summary>
    public bool Capped { get; private set; }

    /// <param name="cells">Each cell's text and its column's SQL type name (null when unknown).</param>
    /// <param name="culture">Second choice for numbers typed as text (e.g. "1,5"); defaults to the current culture.</param>
    public static CellAggregates Compute(IEnumerable<(string? Text, string? SqlType)> cells, CultureInfo? culture = null, CancellationToken cancellationToken = default)
    {
        culture ??= CultureInfo.CurrentCulture;
        var result = new CellAggregates();
        var distinct = new HashSet<ulong>();
        decimal sum = 0;
        var sumOverflowed = false;
        long minDate = 0, maxDate = 0;
        var read = 0;

        foreach (var (text, sqlType) in cells)
        {
            if (read == MaxCells)
            {
                result.Capped = true;
                break;
            }

            if ((++read & 0xFFF) == 0) cancellationToken.ThrowIfCancellationRequested();

            if (text is null || text == "NULL")
            {
                result.NullCount++;
                continue;
            }

            result.Count++;
            distinct.Add(Hash(text));

            var type = BaseType(sqlType);
            var isNumericType = IsNumericType(type);
            var isDateType = type is not null && DateTypes.Contains(type);

            if (!isDateType && TryNumber(text, isNumericType, culture, out var number))
            {
                result.NumericCount++;
                if (!sumOverflowed)
                {
                    try
                    {
                        sum += number;
                    }
                    catch (OverflowException)
                    {
                        sumOverflowed = true;
                    }
                }

                if (result.Min is null || number < result.Min) result.Min = number;
                if (result.Max is null || number > result.Max) result.Max = number;
            }
            else if (!isNumericType && TryDate(text, type, isDateType, culture, out var ticks))
            {
                if (result.MinDate is null || ticks < minDate) (minDate, result.MinDate) = (ticks, text);
                if (result.MaxDate is null || ticks > maxDate) (maxDate, result.MaxDate) = (ticks, text);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        result.Distinct = distinct.Count;
        result.Sum = result.NumericCount > 0 && !sumOverflowed ? sum : null;
        return result;
    }

    /// <summary>A number as the bar shows it: invariant, like the grid, with at most <paramref name="decimals"/> decimals, halves rounded away from zero as ROUND does.</summary>
    public static string Format(decimal value, int decimals = 6) =>
        Math.Round(value, decimals, MidpointRounding.AwayFromZero).ToString(decimals == 0 ? "0" : "0." + new string('#', decimals), CultureInfo.InvariantCulture);

    internal static bool IsNumericType(string? type) => type is not null && NumericTypes.Contains(type);

    // "decimal(18,2)" and "sys.int" come down to "decimal" and "int".
    internal static string? BaseType(string? sqlType)
    {
        if (string.IsNullOrEmpty(sqlType)) return null;
        var name = sqlType!;
        var paren = name.IndexOf('(');
        if (paren >= 0) name = name.Substring(0, paren);
        return name.Substring(name.LastIndexOf('.') + 1).Trim();
    }

    // shortcut: float values beyond decimal's range (about 7.9e28) count as text; switch to double if that matters.
    private static bool TryNumber(string text, bool isNumericType, CultureInfo culture, out decimal value) =>
        decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) ||
        // Thousands separators stay off: "1,5" must never read as 15.
        (!isNumericType && decimal.TryParse(text, NumberStyles.Float, culture, out value));

    private static bool TryDate(string text, string? type, bool isDateType, CultureInfo culture, out long ticks)
    {
        ticks = 0;
        if (string.Equals(type, "time", StringComparison.OrdinalIgnoreCase))
        {
            if (!TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var time)) return false;
            ticks = time.Ticks;
            return true;
        }

        // Untyped text counts as a date only in ISO form (2024-01-31...): DateTime parsing is too lenient otherwise.
        if (!isDateType && !(text.Length >= 10 && char.IsDigit(text[0]) && text[4] == '-' && text[7] == '-')) return false;

        if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) &&
            !(isDateType && DateTimeOffset.TryParse(text, culture, DateTimeStyles.AssumeUniversal, out date)))
        {
            return false;
        }

        ticks = date.UtcTicks;
        return true;
    }

    // 64-bit FNV-1a: DISTINCT over a million long texts without keeping the texts.
    private static ulong Hash(string text)
    {
        var hash = 14695981039346656037UL;
        foreach (var c in text)
        {
            hash = (hash ^ c) * 1099511628211UL;
        }

        return hash;
    }
}
