using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Didyma.Core.Completion;

namespace Didyma.Core.Results;

/// <summary>Grid cells to copy elsewhere: column names, SQL types as SSMS formats them ("decimal(18,2)"), rows with null for NULL.</summary>
public sealed record ResultTable(IReadOnlyList<string> Columns, IReadOnlyList<string?> Types, IReadOnlyList<string?[]> Rows);

/// <summary>Turns grid cells into text for other tools and SQL scripts. Values are the grid's text, so numbers are invariant.</summary>
public static partial class ResultFormatter
{
    /// <summary>SQL Server's limit for one VALUES list.</summary>
    public const int RowsPerInsert = 1000;

    private static readonly Regex JsonNumber = new(@"^-?(0|[1-9]\d*)(\.\d+)?([eE][+-]?\d+)?$", RegexOptions.CultureInvariant);

    public static string Csv(ResultTable table) =>
        Lines(table, ",", value => value is null ? "" : Quoted(value, value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0 || value.Trim().Length != value.Length));

    /// <summary>Tab-separated for pasting into Excel; leading zeros, long digit runs and formulas stay text.</summary>
    public static string TsvForExcel(ResultTable table) => Lines(table, "\t", value =>
    {
        if (value is null) return "";
        var digits = value.Length > 0 && value.All(char.IsDigit);
        if ((digits && (value.Length > 15 || (value.Length > 1 && value[0] == '0'))) || value.StartsWith("=", StringComparison.Ordinal))
        {
            return "=" + Quoted(value, quote: true);
        }

        return Quoted(value, value.IndexOfAny(new[] { '\t', '"', '\r', '\n' }) >= 0);
    });

    public static string Json(ResultTable table)
    {
        var names = UniqueNames(table.Columns);
        var json = new StringBuilder("[");
        for (var r = 0; r < table.Rows.Count; r++)
        {
            json.Append(r == 0 ? "\n  {" : ",\n  {");
            for (var c = 0; c < names.Count; c++)
            {
                if (c > 0) json.Append(", ");
                JsonString(json, names[c]).Append(": ");
                var value = table.Rows[r][c];
                var type = CellAggregates.BaseType(table.Types[c]);
                if (value is null) json.Append("null");
                else if (string.Equals(type, "bit", StringComparison.OrdinalIgnoreCase) && value is "0" or "1") json.Append(value == "1" ? "true" : "false");
                else if (CellAggregates.IsNumericType(type) && JsonNumber.IsMatch(value)) json.Append(value);
                else JsonString(json, value);
            }

            json.Append('}');
        }

        return json.Append(table.Rows.Count == 0 ? "]" : "\n]").ToString();
    }

    public static string Markdown(ResultTable table)
    {
        static string Cell(string? value) => value is null ? "NULL" : value.Replace("|", "\\|").Replace("\r\n", "<br>").Replace("\n", "<br>");

        var md = new StringBuilder();
        md.Append("| ").Append(string.Join(" | ", table.Columns.Select(Cell))).Append(" |\r\n|");
        foreach (var type in table.Types)
        {
            md.Append(CellAggregates.IsNumericType(CellAggregates.BaseType(type)) ? " ---: |" : " --- |");
        }

        foreach (var row in table.Rows)
        {
            md.Append("\r\n| ").Append(string.Join(" | ", row.Select(Cell))).Append(" |");
        }

        return md.ToString();
    }

    /// <summary>"IN (1, 2, 3)" over the distinct non-NULL cells, in the order they appear.</summary>
    public static string InList(ResultTable table)
    {
        var literals = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in table.Rows)
        {
            for (var c = 0; c < row.Length; c++)
            {
                if (row[c] is null) continue;
                var literal = SqlLiteral(row[c], table.Types[c]);
                if (seen.Add(literal)) literals.Add(literal);
            }
        }

        return "IN (" + string.Join(", ", literals) + ")";
    }

    /// <summary>INSERT ... VALUES in batches of <see cref="RowsPerInsert"/> rows.</summary>
    public static string Inserts(ResultTable table, string target)
    {
        var sql = new StringBuilder();
        var columns = string.Join(", ", UniqueNames(table.Columns).Select(Bracketed));
        for (var r = 0; r < table.Rows.Count; r++)
        {
            if (r % RowsPerInsert == 0)
            {
                if (r > 0) sql.Append(";\r\n\r\n");
                sql.Append("INSERT INTO ").Append(target).Append(" (").Append(columns).Append(")\r\nVALUES\r\n    ");
            }
            else
            {
                sql.Append(",\r\n    ");
            }

            var row = table.Rows[r];
            sql.Append('(').Append(string.Join(", ", row.Select((value, c) => SqlLiteral(value, table.Types[c])))).Append(')');
        }

        return table.Rows.Count == 0 ? "" : sql.Append(';').ToString();
    }

    /// <summary>A #temp table with the result's own column types, filled with the rows.</summary>
    public static string TempTable(ResultTable table, string name)
    {
        var sql = CreateTempTable(table, name);
        var inserts = Inserts(table, name);
        return inserts.Length == 0 ? sql : sql + "\r\n\r\n" + inserts;
    }

    /// <summary>
    /// Drops the #temp table when the session has one and creates it with the result's own column
    /// types, every column NULL. The OBJECT_ID check works on every version, DROP TABLE IF EXISTS only from 2016.
    /// </summary>
    /// <param name="name">As SQL takes it, see <see cref="TempTableName"/>.</param>
    public static string CreateTempTable(ResultTable table, string name)
    {
        var names = UniqueNames(table.Columns);
        var sql = new StringBuilder();
        sql.Append("IF OBJECT_ID('tempdb..").Append(name.Replace("'", "''")).Append("') IS NOT NULL DROP TABLE ").Append(name).Append(";\r\n\r\n");
        sql.Append("CREATE TABLE ").Append(name).Append("\r\n(\r\n");
        for (var c = 0; c < names.Count; c++)
        {
            sql.Append("    ").Append(Bracketed(names[c])).Append(' ').Append(ColumnType(table.Types[c])).Append(" NULL").Append(c < names.Count - 1 ? ",\r\n" : "\r\n");
        }

        return sql.Append(");").ToString();
    }

    /// <summary>A typed #temp table name as SQL takes it: trimmed, # added when missing, bracketed only where needed ("Order Lines" is [#Order Lines]); null when it is empty.</summary>
    public static string? TempTableName(string typed)
    {
        var name = typed.Trim();
        if (name.TrimStart('#').Length == 0) return null;
        return SqlIdentifier.Quote(name[0] == '#' ? name : "#" + name);
    }

    /// <summary>A cell as a T-SQL literal of its column's type.</summary>
    public static string SqlLiteral(string? value, string? sqlType)
    {
        if (value is null) return "NULL";
        var type = CellAggregates.BaseType(sqlType)?.ToLowerInvariant();
        if (CellAggregates.IsNumericType(type) &&
            (decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _) || double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _)))
        {
            return value;
        }

        if (type is "binary" or "varbinary" or "image" or "timestamp" or "rowversion" or "geography" or "geometry" &&
            value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && value.Skip(2).All(Uri.IsHexDigit))
        {
            return value;
        }

        // 'yyyy-MM-dd hh:mm:ss' is read day-first for datetime under some languages (British, French, German...); the T form never is.
        if (type is "datetime" or "smalldatetime" && value.Length > 10 && value[10] == ' ') value = value.Substring(0, 10) + "T" + value.Substring(11);

        // N'' only where the column is Unicode: N'' against a varchar column defeats its index.
        var prefix = type is "char" or "varchar" or "text" or "date" or "time" or "datetime" or "datetime2" or "smalldatetime" or "datetimeoffset" or "uniqueidentifier" ? "" : "N";
        return prefix + "'" + value.Replace("'", "''") + "'";
    }

    private static string ColumnType(string? sqlType) => CellAggregates.BaseType(sqlType)?.ToLowerInvariant() switch
    {
        null or "" => "nvarchar(max)",
        "timestamp" or "rowversion" => "binary(8)",
        _ => sqlType!,
    };

    private static string Lines(ResultTable table, string separator, Func<string?, string> cell)
    {
        var text = new StringBuilder(string.Join(separator, table.Columns.Select(cell)));
        foreach (var row in table.Rows)
        {
            text.Append("\r\n").Append(string.Join(separator, row.Select(cell)));
        }

        return text.ToString();
    }

    private static string Quoted(string value, bool quote) => quote ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;

    private static string Bracketed(string name) => "[" + name.Replace("]", "]]") + "]";

    /// <summary>Blank names become Column1, Column2...; repeats get _2, _3 (SELECT a.id, b.id).</summary>
    private static List<string> UniqueNames(IReadOnlyList<string> columns)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new List<string>();
        for (var c = 0; c < columns.Count; c++)
        {
            var name = string.IsNullOrWhiteSpace(columns[c]) ? "Column" + (c + 1).ToString(CultureInfo.InvariantCulture) : columns[c];
            var unique = name;
            for (var n = 2; !used.Add(unique); n++) unique = name + "_" + n.ToString(CultureInfo.InvariantCulture);
            names.Add(unique);
        }

        return names;
    }

    private static StringBuilder JsonString(StringBuilder json, string value)
    {
        json.Append('"');
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '"': json.Append("\\\""); break;
                case '\\': json.Append("\\\\"); break;
                case '\n': json.Append("\\n"); break;
                case '\r': json.Append("\\r"); break;
                case '\t': json.Append("\\t"); break;
                default:
                    if (ch < ' ') json.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                    else json.Append(ch);
                    break;
            }
        }

        return json.Append('"');
    }
}
