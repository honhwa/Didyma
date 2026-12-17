using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace Didyma.Core.Results;

/// <summary>
/// Writes grid rows to an Excel workbook (.xlsx) as they come, so memory stays flat whatever the
/// row count: each sheet's XML goes straight into the zip, strings are inline (no shared-strings
/// table to grow) and only the first rows are held, to size the columns. Integer, decimal, float
/// and money cells become numbers and date/time cells dates when their text parses exactly;
/// everything else stays text, and NULL is an empty cell.
/// </summary>
public static class XlsxWriter
{
    /// <summary>Excel's rows per sheet, the header included; more rows go on "Results (2)", "Results (3)"…</summary>
    public const int MaxRowsPerSheet = 1_048_576;

    /// <summary>Excel's limit for the text of one cell; longer text is cut.</summary>
    public const int MaxCellLength = 32_767;

    private const int SampleRows = 100;
    private const int MaxWidth = 60;
    private const string SheetName = "Results";
    private const NumberStyles ExactNumber = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
    private const NumberStyles FloatNumber = ExactNumber | NumberStyles.AllowExponent;

    // cellXfs in Styles: 1 bold header, 2 date, 3 date and time, 4 date and time with milliseconds.
    private const string HeaderStyle = "1";
    private const string DateStyle = "2";
    private const string DateTimeStyle = "3";
    private const string DateTimeFractionStyle = "4";

    private const string Declaration = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\r\n";
    private const string MainNamespace = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string RelationshipsNamespace = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string OfficeRelationships = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    private const string Styles = Declaration + "<styleSheet xmlns=\"" + MainNamespace + "\">" +
        "<numFmts count=\"3\"><numFmt numFmtId=\"164\" formatCode=\"yyyy-mm-dd\"/><numFmt numFmtId=\"165\" formatCode=\"yyyy-mm-dd hh:mm:ss\"/><numFmt numFmtId=\"166\" formatCode=\"yyyy-mm-dd hh:mm:ss.000\"/></numFmts>" +
        "<fonts count=\"2\"><font><sz val=\"11\"/><name val=\"Calibri\"/></font><font><b/><sz val=\"11\"/><name val=\"Calibri\"/></font></fonts>" +
        "<fills count=\"2\"><fill><patternFill patternType=\"none\"/></fill><fill><patternFill patternType=\"gray125\"/></fill></fills>" +
        "<borders count=\"1\"><border><left/><right/><top/><bottom/><diagonal/></border></borders>" +
        "<cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs>" +
        "<cellXfs count=\"5\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\"/>" +
        "<xf numFmtId=\"0\" fontId=\"1\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyFont=\"1\"/>" +
        "<xf numFmtId=\"164\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyNumberFormat=\"1\"/>" +
        "<xf numFmtId=\"165\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyNumberFormat=\"1\"/>" +
        "<xf numFmtId=\"166\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyNumberFormat=\"1\"/></cellXfs>" +
        "<cellStyles count=\"1\"><cellStyle name=\"Normal\" xfId=\"0\" builtinId=\"0\"/></cellStyles></styleSheet>";

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly DateTime ExcelEpoch = new(1899, 12, 30);
    // Excel counts a 29 February 1900 that never was, so its serials before March 1900 are a day off; such dates stay text.
    private static readonly DateTime FirstExactDate = new(1900, 3, 1);

    private enum Kind
    {
        Text,
        Exact,
        Float,
        Date,
    }

    /// <param name="columns">Header names, in the order of the cells in each row.</param>
    /// <param name="types">Each column's SQL type as SSMS shows it ("decimal(18,2)"); null when unknown.</param>
    /// <param name="rows">Each row's cells as the grid shows them, null for NULL; read once, in order.</param>
    /// <param name="rowsPerSheet">Rows per sheet, the header included; smaller only in tests.</param>
    public static void Write(Stream output, IReadOnlyList<string> columns, IReadOnlyList<string?> types, IEnumerable<string?[]> rows, int rowsPerSheet = MaxRowsPerSheet)
    {
        var kinds = types.Select(KindOf).ToArray();
        var letters = Enumerable.Range(0, columns.Count).Select(ColumnLetters).ToArray();
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        using var source = rows.GetEnumerator();
        var sample = new List<string?[]>();
        while (sample.Count < SampleRows && source.MoveNext()) sample.Add(source.Current);
        var columnsXml = Columns(columns, sample);

        using var all = sample.Concat(Rest(source)).GetEnumerator();
        var more = all.MoveNext();
        var sheets = 0;
        do
        {
            sheets++;
            using var sheet = new StreamWriter(zip.CreateEntry($"xl/worksheets/sheet{sheets}.xml", CompressionLevel.Fastest).Open(), Utf8, 1 << 16);
            sheet.Write(Declaration + "<worksheet xmlns=\"" + MainNamespace + "\"><sheetViews><sheetView workbookViewId=\"0\">" +
                "<pane ySplit=\"1\" topLeftCell=\"A2\" activePane=\"bottomLeft\" state=\"frozen\"/></sheetView></sheetViews>" + columnsXml + "<sheetData>");
            WriteRow(sheet, 1, columns.ToArray(), kinds, letters, header: true);
            for (var row = 2; more && row <= rowsPerSheet; row++)
            {
                WriteRow(sheet, row, all.Current, kinds, letters, header: false);
                more = all.MoveNext();
            }

            sheet.Write("</sheetData></worksheet>");
        }
        while (more);

        var numbers = Enumerable.Range(1, sheets).Select(n => n.ToString(CultureInfo.InvariantCulture)).ToList();
        Add(zip, "[Content_Types].xml", "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
            "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
            "<Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>" +
            "<Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/>" +
            string.Concat(numbers.Select(n => $"<Override PartName=\"/xl/worksheets/sheet{n}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>")) +
            "</Types>");
        Add(zip, "_rels/.rels", $"<Relationships xmlns=\"{RelationshipsNamespace}\"><Relationship Id=\"rId1\" Type=\"{OfficeRelationships}/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>");
        Add(zip, "xl/workbook.xml", $"<workbook xmlns=\"{MainNamespace}\" xmlns:r=\"{OfficeRelationships}\"><bookViews><workbookView/></bookViews><sheets>" +
            string.Concat(numbers.Select(n => $"<sheet name=\"{(n == "1" ? SheetName : $"{SheetName} ({n})")}\" sheetId=\"{n}\" r:id=\"rId{n}\"/>")) +
            "</sheets></workbook>");
        Add(zip, "xl/_rels/workbook.xml.rels", $"<Relationships xmlns=\"{RelationshipsNamespace}\">" +
            string.Concat(numbers.Select(n => $"<Relationship Id=\"rId{n}\" Type=\"{OfficeRelationships}/worksheet\" Target=\"worksheets/sheet{n}.xml\"/>")) +
            $"<Relationship Id=\"rIdStyles\" Type=\"{OfficeRelationships}/styles\" Target=\"styles.xml\"/></Relationships>");
        using var styles = new StreamWriter(zip.CreateEntry("xl/styles.xml").Open(), Utf8);
        styles.Write(Styles);
    }

    private static IEnumerable<string?[]> Rest(IEnumerator<string?[]> source)
    {
        while (source.MoveNext()) yield return source.Current;
    }

    private static void Add(ZipArchive zip, string name, string xml)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name).Open(), Utf8);
        writer.Write(Declaration + xml);
    }

    private static void WriteRow(StreamWriter sheet, int row, string?[] cells, Kind[] kinds, string[] letters, bool header)
    {
        var number = row.ToString(CultureInfo.InvariantCulture);
        sheet.Write("<row r=\"" + number + "\">");
        for (var c = 0; c < letters.Length; c++)
        {
            var text = c < cells.Length ? cells[c] : null;
            if (text is null) continue;
            sheet.Write("<c r=\"");
            sheet.Write(letters[c]);
            sheet.Write(number);
            var kind = header ? Kind.Text : kinds[c];
            if (kind is Kind.Exact or Kind.Float && IsNumber(text, kind == Kind.Exact))
            {
                sheet.Write("\"><v>");
                sheet.Write(text);
                sheet.Write("</v></c>");
            }
            else if (kind == Kind.Date && TryDateSerial(text, out var serial, out var style))
            {
                sheet.Write("\" s=\"");
                sheet.Write(style);
                sheet.Write("\"><v>");
                sheet.Write(serial);
                sheet.Write("</v></c>");
            }
            else
            {
                sheet.Write(header ? "\" s=\"" + HeaderStyle + "\" t=\"inlineStr\"><is><t" : "\" t=\"inlineStr\"><is><t");
                if (text.Length > 0 && (char.IsWhiteSpace(text[0]) || char.IsWhiteSpace(text[text.Length - 1]))) sheet.Write(" xml:space=\"preserve\"");
                sheet.Write('>');
                sheet.Write(Escape(text));
                sheet.Write("</t></is></c>");
            }
        }

        sheet.Write("</row>");
    }

    private static Kind KindOf(string? sqlType)
    {
        var type = CellAggregates.BaseType(sqlType)?.ToLowerInvariant();
        return type switch
        {
            "float" or "real" => Kind.Float,
            "date" or "datetime" or "datetime2" or "smalldatetime" => Kind.Date,
            _ => CellAggregates.IsNumericType(type) ? Kind.Exact : Kind.Text,
        };
    }

    /// <summary>
    /// Whether the grid's text is a number Excel can take as it is: invariant, no thousands
    /// separators, and for exact types at most 15 significant digits, since Excel keeps no more and
    /// would round an id or an amount without a word.
    /// </summary>
    internal static bool IsNumber(string text, bool exact)
    {
        if (!exact) return double.TryParse(text, FloatNumber, CultureInfo.InvariantCulture, out _);
        if (!decimal.TryParse(text, ExactNumber, CultureInfo.InvariantCulture, out _)) return false;

        // Leading zeros and the zeros that end a fraction do not count.
        var end = text.Length;
        if (text.IndexOf('.') >= 0)
        {
            while (end > 0 && text[end - 1] == '0') end--;
        }

        var start = 0;
        while (start < end && text[start] is '-' or '0' or '.') start++;
        var digits = 0;
        for (var i = start; i < end; i++)
        {
            if (text[i] != '.') digits++;
        }

        return digits <= 15;
    }

    /// <summary>A date or date and time as SSMS shows it ("2024-01-31 13:45:10.123") as an Excel serial number, with the format to show it in.</summary>
    internal static bool TryDateSerial(string text, out string serial, out string style)
    {
        serial = style = "";
        if (!CellValueParser.TryDate(text, out var date) || date < FirstExactDate) return false;
        serial = (date - ExcelEpoch).TotalDays.ToString("R", CultureInfo.InvariantCulture);
        style = text.Length == 10 ? DateStyle : text.IndexOf('.') > 0 ? DateTimeFractionStyle : DateTimeStyle;
        return true;
    }

    /// <summary>Text safe for XML 1.0 and Excel: &amp;, &lt; and &gt; escaped, characters XML forbids dropped, cut at <see cref="MaxCellLength"/>.</summary>
    internal static string Escape(string text)
    {
        var length = Math.Min(text.Length, MaxCellLength);
        if (length < text.Length && char.IsHighSurrogate(text[length - 1])) length--; // not half a pair at the cut
        StringBuilder? escaped = null;
        for (var i = 0; i < length; i++)
        {
            var c = text[i];
            string? replacement = c switch
            {
                '&' => "&amp;",
                '<' => "&lt;",
                '>' => "&gt;",
                _ => null,
            };
            if (replacement is null && char.IsHighSurrogate(c) && i + 1 < length && char.IsLowSurrogate(text[i + 1]))
            {
                escaped?.Append(c).Append(text[++i]);
                continue;
            }

            if (replacement is null && !(c < ' ' ? c is not ('\t' or '\n' or '\r') : char.IsSurrogate(c) || c is '\uFFFE' or '\uFFFF'))
            {
                escaped?.Append(c);
                continue;
            }

            escaped ??= new StringBuilder(length + 16).Append(text, 0, i);
            escaped.Append(replacement);
        }

        return escaped?.ToString() ?? (length == text.Length ? text : text.Substring(0, length));
    }

    /// <summary>The &lt;cols&gt; element: each column as wide as its header or the widest of the first rows, within reason.</summary>
    private static string Columns(IReadOnlyList<string> columns, List<string?[]> sample)
    {
        var xml = new StringBuilder("<cols>");
        for (var c = 0; c < columns.Count; c++)
        {
            var longest = sample.Select(row => c < row.Length ? row[c]?.Length ?? 0 : 0).DefaultIfEmpty(0).Max();
            var width = Math.Min(MaxWidth, Math.Max(columns[c].Length, longest) + 2);
            var index = (c + 1).ToString(CultureInfo.InvariantCulture);
            xml.Append("<col min=\"").Append(index).Append("\" max=\"").Append(index).Append("\" width=\"").Append(width.ToString(CultureInfo.InvariantCulture)).Append("\" customWidth=\"1\"/>");
        }

        return xml.Append("</cols>").ToString();
    }

    /// <summary>A, B, … Z, AA, AB…</summary>
    private static string ColumnLetters(int index)
    {
        var letters = "";
        for (var n = index + 1; n > 0; n = (n - 1) / 26) letters = (char)('A' + (n - 1) % 26) + letters;
        return letters;
    }
}
