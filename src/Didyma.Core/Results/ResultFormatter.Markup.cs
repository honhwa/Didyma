using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Xml;

namespace Didyma.Core.Results;

public static partial class ResultFormatter
{
    /// <summary>A &lt;Row&gt; element per row under &lt;Results&gt;, an element per column; a NULL leaves its element out, as FOR XML PATH does.</summary>
    public static string Xml(ResultTable table)
    {
        var names = UniqueNames(table.Columns).Select(XmlConvert.EncodeLocalName).ToList();
        var text = new StringBuilder();
        using (var xml = XmlWriter.Create(text, new XmlWriterSettings { Indent = true, IndentChars = "  ", NewLineChars = "\r\n", NewLineHandling = NewLineHandling.None, OmitXmlDeclaration = true }))
        {
            xml.WriteStartElement("Results");
            foreach (var row in table.Rows)
            {
                xml.WriteStartElement("Row");
                for (var c = 0; c < names.Count; c++)
                {
                    if (row[c] is { } value) xml.WriteElementString(names[c], value);
                }

                xml.WriteEndElement();
            }

            xml.WriteEndElement();
        }

        return text.ToString();
    }

    /// <summary>An HTML table with a header row and borders; numeric columns right-aligned, NULL as "NULL".</summary>
    public static string Html(ResultTable table)
    {
        static string Encode(string text) => WebUtility.HtmlEncode(text).Replace("\r\n", "<br>").Replace("\n", "<br>");

        var right = table.Types.Select(t => CellAggregates.IsNumericType(CellAggregates.BaseType(t))).ToList();
        var html = new StringBuilder("<table border=\"1\" cellspacing=\"0\" cellpadding=\"4\" style=\"border-collapse: collapse\">\r\n<thead>\r\n<tr>");
        foreach (var name in table.Columns) html.Append("<th>").Append(Encode(name)).Append("</th>");
        html.Append("</tr>\r\n</thead>\r\n<tbody>\r\n");
        foreach (var row in table.Rows)
        {
            html.Append("<tr>");
            for (var c = 0; c < row.Length; c++)
            {
                html.Append(right[c] ? "<td align=\"right\">" : "<td>").Append(row[c] is { } value ? Encode(value) : "NULL").Append("</td>");
            }

            html.Append("</tr>\r\n");
        }

        return html.Append("</tbody>\r\n</table>").ToString();
    }

    /// <summary>
    /// <paramref name="fragment"/> in the clipboard's HTML format (CF_HTML), so Word, Outlook and Excel
    /// paste a formatted table. The header's offsets count UTF-8 bytes, the encoding the format requires.
    /// </summary>
    public static string ClipboardHtml(string fragment)
    {
        const string header = "Version:0.9\r\nStartHTML:{0:D10}\r\nEndHTML:{1:D10}\r\nStartFragment:{2:D10}\r\nEndFragment:{3:D10}\r\n";
        const string before = "<html><head><meta charset=\"utf-8\"></head><body>\r\n<!--StartFragment-->";
        const string after = "<!--EndFragment-->\r\n</body></html>";
        var startHtml = string.Format(CultureInfo.InvariantCulture, header, 0, 0, 0, 0).Length; // ASCII: chars are bytes
        var startFragment = startHtml + Encoding.UTF8.GetByteCount(before);
        var endFragment = startFragment + Encoding.UTF8.GetByteCount(fragment);
        var endHtml = endFragment + Encoding.UTF8.GetByteCount(after);
        return string.Format(CultureInfo.InvariantCulture, header, startHtml, endHtml, startFragment, endFragment) + before + fragment + after;
    }
}
