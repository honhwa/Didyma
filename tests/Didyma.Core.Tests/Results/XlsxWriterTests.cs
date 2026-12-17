using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Xml.Linq;
using Didyma.Core.Results;
using Xunit;

namespace Didyma.Core.Tests.Results;

public sealed class XlsxWriterTests
{
    private static readonly XNamespace Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace Relationships = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    [Fact]
    public void Writes_a_package_excel_can_open()
    {
        using var zip = Write(new[] { "Id" }, new[] { "int" }, new[] { new string?[] { "1" } });

        var types = Part(zip, "[Content_Types].xml").Root!;
        XNamespace content = "http://schemas.openxmlformats.org/package/2006/content-types";
        Assert.Equal(new[] { "/xl/workbook.xml", "/xl/styles.xml", "/xl/worksheets/sheet1.xml" }, types.Elements(content + "Override").Select(o => (string)o.Attribute("PartName")!));
        Assert.Contains(types.Elements(content + "Default"), d => (string)d.Attribute("Extension")! == "rels");
        Assert.Equal("xl/workbook.xml", (string)Part(zip, "_rels/.rels").Root!.Elements().Single().Attribute("Target")!);

        var sheet = Part(zip, "xl/workbook.xml").Root!.Element(Main + "sheets")!.Elements(Main + "sheet").Single();
        Assert.Equal("Results", (string)sheet.Attribute("name")!);
        var targets = Part(zip, "xl/_rels/workbook.xml.rels").Root!.Elements().ToDictionary(r => (string)r.Attribute("Id")!, r => (string)r.Attribute("Target")!);
        Assert.Equal("worksheets/sheet1.xml", targets[(string)sheet.Attribute(Relationships + "id")!]);
        Assert.Contains("styles.xml", targets.Values);
        Assert.NotNull(Part(zip, "xl/styles.xml").Root!.Element(Main + "cellXfs"));
    }

    [Fact]
    public void Header_is_bold_and_frozen_and_columns_are_sized()
    {
        using var zip = Write(new[] { "Id", "Description" }, new[] { "int", "nvarchar(max)" }, new[] { new string?[] { "1", new string('x', 500) } });

        var sheet = Part(zip, "xl/worksheets/sheet1.xml").Root!;
        Assert.Equal("frozen", (string)sheet.Descendants(Main + "pane").Single().Attribute("state")!);
        Assert.Equal(new[] { "1", "1" }, Row(sheet, 1).Select(c => (string)c.Attribute("s")!));
        Assert.Equal(new[] { "Id", "Description" }, Row(sheet, 1).Select(Text));
        Assert.Equal(new[] { "4", "60" }, sheet.Descendants(Main + "col").Select(c => (string)c.Attribute("width")!));
    }

    [Fact]
    public void Numbers_and_dates_are_typed_by_the_column_and_everything_else_is_text()
    {
        using var zip = Write(
            new[] { "Id", "Price", "Ratio", "Active", "Day", "At", "Exact", "Small", "Name", "Total", "Ref", "Old" },
            new[] { "int", "decimal(18,2)", "float", "bit", "date", "datetime", "datetime2(7)", "smalldatetime", "nvarchar(50)", "money", "bigint", "date" },
            new[]
            {
                new string?[] { "7", "-10.50", "1.5E+20", "1", "2024-01-31", "2024-01-31 12:00:00.000", "2024-01-31 06:00:00.1234567", "2024-01-31 18:00:00", "007", "1,5", "1234567890123456789", "1899-12-31" },
                new string?[] { null, null, null, null, null, null, null, null, "", null, null, null },
            });

        var cells = Row(Part(zip, "xl/worksheets/sheet1.xml").Root!, 2).ToDictionary(c => (string)c.Attribute("r")!);
        Assert.Equal(("7", null, null), Value(cells["A2"]));
        Assert.Equal(("-10.50", null, null), Value(cells["B2"]));
        Assert.Equal(("1.5E+20", null, null), Value(cells["C2"]));
        Assert.Equal(("1", null, null), Value(cells["D2"]));
        Assert.Equal(("45322", null, "2"), Value(cells["E2"]));
        Assert.Equal(("45322.5", null, "4"), Value(cells["F2"]));
        Assert.Equal(("45322.250001428896", null, "4"), Value(cells["G2"]));
        Assert.Equal(("45322.75", null, "3"), Value(cells["H2"]));
        Assert.Equal("007", Text(cells["I2"]));
        // Not a number as the grid writes them, too long for Excel to keep exactly, before Excel's calendar: text.
        Assert.Equal("1,5", Text(cells["J2"]));
        Assert.Equal("1234567890123456789", Text(cells["K2"]));
        Assert.Equal("1899-12-31", Text(cells["L2"]));

        // NULL is no cell at all; an empty string is an empty text cell.
        Assert.Equal(new[] { "I3" }, Row(Part(zip, "xl/worksheets/sheet1.xml").Root!, 3).Select(c => (string)c.Attribute("r")!));
    }

    [Fact]
    public void Rows_beyond_a_sheet_continue_on_the_next_with_the_header_again()
    {
        var rows = Enumerable.Range(1, 5).Select(n => new string?[] { n.ToString() }).ToList();
        using var zip = Write(new[] { "Id" }, new[] { "int" }, rows, rowsPerSheet: 3);

        Assert.Equal(new[] { "Results", "Results (2)", "Results (3)" },
            Part(zip, "xl/workbook.xml").Root!.Descendants(Main + "sheet").Select(s => (string)s.Attribute("name")!));
        Assert.Contains("/xl/worksheets/sheet3.xml", Part(zip, "[Content_Types].xml").ToString());
        var sheets = Enumerable.Range(1, 3).Select(n => Part(zip, $"xl/worksheets/sheet{n}.xml").Root!.Descendants(Main + "row").ToList()).ToList();
        Assert.Equal(new[] { 3, 3, 2 }, sheets.Select(s => s.Count));
        Assert.All(sheets, s => Assert.Equal("Id", Text(s[0].Elements().Single())));
        Assert.Equal(new[] { "1", "2", "3", "4", "5" }, sheets.SelectMany(s => s.Skip(1)).Select(r => r.Element(Main + "c")!.Element(Main + "v")!.Value));
        Assert.Equal(new[] { "1", "2", "3", "1", "2", "3", "1", "2" }, sheets.SelectMany(s => s).Select(r => (string)r.Attribute("r")!));
    }

    [Fact]
    public void An_empty_result_is_a_sheet_with_its_header()
    {
        using var zip = Write(new[] { "Id" }, new[] { "int" }, new List<string?[]>());

        Assert.Equal("Id", Text(Part(zip, "xl/worksheets/sheet1.xml").Root!.Descendants(Main + "c").Single()));
    }

    [Fact]
    public void Text_is_escaped_cut_to_excels_limit_and_stripped_of_what_xml_forbids()
    {
        var emoji = "\U0001F600";
        var cut = new string('a', XlsxWriter.MaxCellLength - 1) + emoji;
        using var zip = Write(new[] { "A", "B", "C", "D" }, new[] { "nvarchar(max)", "nvarchar(max)", "nvarchar(max)", "nvarchar(max)" }, new[]
        {
            new string?[] { "<b> & \"x\" 'y'", "a\u0001b\u0000c\ud800d\uFFFEe" + emoji, "  padded\r\nlines\t", new string('z', 40_000) },
            new string?[] { cut, null, null, null },
        });

        var sheet = Part(zip, "xl/worksheets/sheet1.xml").Root!;
        var cells = Row(sheet, 2).ToList();
        Assert.Equal("<b> & \"x\" 'y'", Text(cells[0]));
        Assert.Equal("abcde" + emoji, Text(cells[1]));
        Assert.Equal("  padded\nlines\t", Text(cells[2]));
        Assert.Equal("preserve", (string)cells[2].Descendants(Main + "t").Single().Attribute(XNamespace.Xml + "space")!);
        Assert.Equal(XlsxWriter.MaxCellLength, Text(cells[3]).Length);
        // A pair is never split at the cut.
        Assert.Equal(XlsxWriter.MaxCellLength - 1, Text(Row(sheet, 3).Single()).Length);
    }

    [Theory]
    [InlineData("12.50", true, true)]
    [InlineData("-0.000000000000000001", true, true)]
    [InlineData("123456789012345", true, true)]
    [InlineData("1234567890123456", true, false)]
    [InlineData("1.50000000000000000000", true, true)]
    [InlineData("1234567890.1234567", true, false)]
    [InlineData("1,5", true, false)]
    [InlineData(" 1", true, false)]
    [InlineData("1E+20", true, false)]
    [InlineData("1E+20", false, true)]
    [InlineData("-1.7976931348623157E+308", false, true)]
    [InlineData("abc", false, false)]
    public void Numbers_are_taken_only_when_excel_keeps_them_exactly(string text, bool exact, bool expected) =>
        Assert.Equal(expected, XlsxWriter.IsNumber(text, exact));

    private static ZipArchive Write(string[] columns, string?[] types, IEnumerable<string?[]> rows, int rowsPerSheet = XlsxWriter.MaxRowsPerSheet)
    {
        var stream = new MemoryStream();
        XlsxWriter.Write(stream, columns, types, rows, rowsPerSheet);
        stream.Position = 0;
        return new ZipArchive(stream, ZipArchiveMode.Read);
    }

    private static XDocument Part(ZipArchive zip, string name)
    {
        using var stream = zip.GetEntry(name)!.Open();
        return XDocument.Load(stream, LoadOptions.PreserveWhitespace);
    }

    private static IEnumerable<XElement> Row(XElement sheet, int row) =>
        sheet.Descendants(Main + "row").Single(r => (string)r.Attribute("r")! == row.ToString()).Elements(Main + "c");

    private static string Text(XElement cell)
    {
        Assert.Equal("inlineStr", (string)cell.Attribute("t")!);
        return cell.Element(Main + "is")!.Element(Main + "t")!.Value;
    }

    private static (string Value, string? Type, string? Style) Value(XElement cell) =>
        (cell.Element(Main + "v")!.Value, (string?)cell.Attribute("t"), (string?)cell.Attribute("s"));
}
