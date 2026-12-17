using System;
using System.Data.SqlTypes;
using System.Globalization;

namespace Didyma.Core.Results;

/// <summary>
/// A grid cell's text back as a value of its column's SQL type, for SqlBulkCopy. Parsing is exact
/// and invariant, for the text as SSMS shows it: "2024-01-31 13:45:10.123", "12.50", "0x0A1B".
/// </summary>
public static class CellValueParser
{
    private const NumberStyles Integer = NumberStyles.AllowLeadingSign;
    private const NumberStyles Exact = Integer | NumberStyles.AllowDecimalPoint;
    private const NumberStyles Float = Exact | NumberStyles.AllowExponent;

    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static readonly string[] DateFormats = { "yyyy-MM-dd", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss.FFFFFFF" };
    private static readonly string[] OffsetFormats = { "yyyy-MM-dd HH:mm:ss zzz", "yyyy-MM-dd HH:mm:ss.FFFFFFF zzz" };
    private static readonly string[] TimeFormats = { @"hh\:mm\:ss", @"hh\:mm\:ss\.FFFFFFF" };

    /// <param name="text">The cell as the grid shows it; null for NULL.</param>
    /// <param name="sqlType">Its column's SQL type as SSMS shows it ("decimal(18,2)"); null when unknown.</param>
    /// <returns><see cref="DBNull"/> for NULL; the text itself for text types and types not listed here.</returns>
    /// <exception cref="FormatException">The text is not a value of its type.</exception>
    public static object Parse(string? text, string? sqlType)
    {
        if (text is null) return DBNull.Value;
        object? value = CellAggregates.BaseType(sqlType)?.ToLowerInvariant() switch
        {
            "bigint" => long.TryParse(text, Integer, Invariant, out var number) ? number : null,
            "int" => int.TryParse(text, Integer, Invariant, out var number) ? number : null,
            "smallint" => short.TryParse(text, Integer, Invariant, out var number) ? number : null,
            "tinyint" => byte.TryParse(text, Integer, Invariant, out var number) ? number : null,
            "bit" => text switch { "1" => true, "0" => false, _ => bool.TryParse(text, out var flag) ? flag : null },
            "decimal" or "numeric" => Decimal(text),
            "money" or "smallmoney" => decimal.TryParse(text, Exact, Invariant, out var number) ? number : null,
            "float" => double.TryParse(text, Float, Invariant, out var number) ? number : null,
            "real" => float.TryParse(text, Float, Invariant, out var number) ? number : null,
            "date" or "datetime" or "datetime2" or "smalldatetime" => TryDate(text, out var date) ? date : null,
            "datetimeoffset" => DateTimeOffset.TryParseExact(text, OffsetFormats, Invariant, DateTimeStyles.None, out var offset) ? offset : null,
            "time" => TimeSpan.TryParseExact(text, TimeFormats, Invariant, out var time) ? time : null,
            "uniqueidentifier" => Guid.TryParse(text, out var guid) ? guid : null,
            // The CLR types too: the grid shows them as their bytes.
            "binary" or "varbinary" or "image" or "timestamp" or "rowversion" or "geography" or "geometry" or "hierarchyid" => Bytes(text),
            _ => text,
        };
        return value ?? throw new FormatException($"'{Shorten(text)}' is not a valid {sqlType} value.");
    }

    /// <summary>A date, or a date and time with up to 7 decimals, as SSMS shows date, datetime, datetime2 and smalldatetime.</summary>
    internal static bool TryDate(string text, out DateTime date) =>
        DateTime.TryParseExact(text, DateFormats, Invariant, DateTimeStyles.None, out date);

    // SqlDecimal, not decimal: .NET's decimal holds 28 digits and rounds the rest of a decimal(38) away without a word.
    private static object? Decimal(string text)
    {
        try
        {
            return SqlDecimal.Parse(text);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or SqlTypeException)
        {
            return null;
        }
    }

    private static byte[]? Bytes(string text)
    {
        if (text.Length % 2 != 0 || !text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return null;
        var bytes = new byte[text.Length / 2 - 1];
        for (var i = 0; i < bytes.Length; i++)
        {
            char high = text[2 + 2 * i], low = text[3 + 2 * i];
            if (!Uri.IsHexDigit(high) || !Uri.IsHexDigit(low)) return null;
            bytes[i] = (byte)(Uri.FromHex(high) * 16 + Uri.FromHex(low));
        }

        return bytes;
    }

    private static string Shorten(string text) => text.Length <= 50 ? text : text.Substring(0, 50) + "…";
}
