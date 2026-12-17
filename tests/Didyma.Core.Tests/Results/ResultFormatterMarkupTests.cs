using System.Globalization;
using System.Text;
using Didyma.Core.Results;
using Xunit;

namespace Didyma.Core.Tests.Results;

public sealed class ResultFormatterMarkupTests
{
    private static readonly ResultTable Orders = new(
        new[] { "Id", "Order Date", "Note" },
        new[] { "int", "date", "nvarchar(50)" },
        new[]
        {
            new string?[] { "1", "2024-01-02", "Nuts & Bolts <toys>" },
            new string?[] { "2", null, "line 1\nline 2" },
        });

    [Fact]
    public void Xml_writes_a_row_element_per_row_and_leaves_nulls_out()
    {
        Assert.Equal(
            "<Results>\r\n  <Row>\r\n    <Id>1</Id>\r\n    <Order_x0020_Date>2024-01-02</Order_x0020_Date>\r\n    <Note>Nuts &amp; Bolts &lt;toys&gt;</Note>\r\n  </Row>\r\n" +
            "  <Row>\r\n    <Id>2</Id>\r\n    <Note>line 1\nline 2</Note>\r\n  </Row>\r\n</Results>",
            ResultFormatter.Xml(Orders));
    }

    [Fact]
    public void Html_escapes_text_right_aligns_numbers_and_shows_null()
    {
        Assert.Equal(
            "<table border=\"1\" cellspacing=\"0\" cellpadding=\"4\" style=\"border-collapse: collapse\">\r\n<thead>\r\n<tr><th>Id</th><th>Order Date</th><th>Note</th></tr>\r\n</thead>\r\n<tbody>\r\n" +
            "<tr><td align=\"right\">1</td><td>2024-01-02</td><td>Nuts &amp; Bolts &lt;toys&gt;</td></tr>\r\n" +
            "<tr><td align=\"right\">2</td><td>NULL</td><td>line 1<br>line 2</td></tr>\r\n</tbody>\r\n</table>",
            ResultFormatter.Html(Orders));
    }

    [Fact]
    public void Clipboard_html_offsets_point_at_the_fragment_in_utf8_bytes()
    {
        const string fragment = "<table><tr><td>Café ☕</td></tr></table>";

        var bytes = Encoding.UTF8.GetBytes(ResultFormatter.ClipboardHtml(fragment));
        var text = Encoding.UTF8.GetString(bytes);

        int Offset(string name)
        {
            var at = text.IndexOf(name + ":", System.StringComparison.Ordinal) + name.Length + 1;
            return int.Parse(text.Substring(at, 10), CultureInfo.InvariantCulture);
        }

        Assert.StartsWith("Version:0.9\r\n", text);
        Assert.Equal(fragment, Encoding.UTF8.GetString(bytes, Offset("StartFragment"), Offset("EndFragment") - Offset("StartFragment")));
        Assert.StartsWith("<html>", Encoding.UTF8.GetString(bytes, Offset("StartHTML"), 6));
        Assert.Equal(bytes.Length, Offset("EndHTML"));
    }

    [Fact]
    public void Column_names_are_bracketed_only_where_sql_needs_it()
    {
        var table = new ResultTable(new[] { "Id", "Order Date", "Order", "", "Id" }, new string?[5], new string?[0][]);

        Assert.Equal("Id, [Order Date], [Order], Column4, Id_2", ResultFormatter.ColumnNames(table));
    }

    [Fact]
    public void Column_names_with_types_read_as_a_column_list()
    {
        var table = new ResultTable(new[] { "Id", "Order Date", "Version", "Note" }, new[] { "int", "date", "timestamp", null }, new string?[0][]);

        Assert.Equal("Id int,\r\n[Order Date] date,\r\nVersion binary(8),\r\nNote nvarchar(max)", ResultFormatter.ColumnNamesAndTypes(table));
    }
}
