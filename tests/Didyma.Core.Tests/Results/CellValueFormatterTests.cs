using Didyma.Core.Results;
using Xunit;

namespace Didyma.Core.Tests.Results;

public sealed class CellValueFormatterTests
{
    [Fact]
    public void Json_is_indented_with_strings_and_numbers_kept_as_written()
    {
        var (kind, text) = CellValueFormatter.Pretty(" {\"id\":1,\"tags\":[\"a\",\"b \\\"c\\\" \\u00e9\"],\"price\":-1.5e3,\"empty\":{},\"none\":[],\"ok\":true,\"note\":null} ");

        Assert.Equal(CellValueKind.Json, kind);
        Assert.Equal(
            "{\r\n  \"id\": 1,\r\n  \"tags\": [\r\n    \"a\",\r\n    \"b \\\"c\\\" \\u00e9\"\r\n  ],\r\n  \"price\": -1.5e3,\r\n  \"empty\": {},\r\n  \"none\": [],\r\n  \"ok\": true,\r\n  \"note\": null\r\n}",
            text);
    }

    [Theory]
    [InlineData("{\"a\":1,}")]
    [InlineData("{\"a\" 1}")]
    [InlineData("[01]")]
    [InlineData("[1.]")]
    [InlineData("{'a':1}")]
    [InlineData("[\"tab\tinside\"]")]
    [InlineData("[\"bad \\x escape\"]")]
    [InlineData("[1] trailing")]
    [InlineData("[tru]")]
    [InlineData("{\"a\":1")]
    public void Invalid_json_stays_text(string value)
    {
        Assert.Equal((CellValueKind.Text, value), CellValueFormatter.Pretty(value));
    }

    [Fact]
    public void Deep_nesting_stays_text_instead_of_overflowing()
    {
        var value = new string('[', 5000) + new string(']', 5000);

        Assert.Equal(CellValueKind.Text, CellValueFormatter.Pretty(value).Kind);
    }

    [Fact]
    public void Xml_fragments_are_indented()
    {
        var (kind, text) = CellValueFormatter.Pretty("<row id=\"1\"><name>Desk</name></row><row id=\"2\"><name>Lamp &amp; shade</name></row>");

        Assert.Equal(CellValueKind.Xml, kind);
        Assert.Equal("<row id=\"1\">\r\n  <name>Desk</name>\r\n</row>\r\n<row id=\"2\">\r\n  <name>Lamp &amp; shade</name>\r\n</row>", text);
    }

    [Fact]
    public void Xml_with_a_declaration_is_indented_without_it()
    {
        var (kind, text) = CellValueFormatter.Pretty("<?xml version=\"1.0\" encoding=\"utf-16\"?><a><b/></a>");

        Assert.Equal(CellValueKind.Xml, kind);
        Assert.Equal("<a>\r\n  <b />\r\n</a>", text);
    }

    [Theory]
    [InlineData("<a><b></a>")]
    [InlineData("<!DOCTYPE a [<!ENTITY x \"y\">]><a>&x;</a>")]
    [InlineData("< not xml")]
    [InlineData("plain text")]
    [InlineData("123")]
    public void Anything_else_stays_text(string value)
    {
        Assert.Equal((CellValueKind.Text, value), CellValueFormatter.Pretty(value));
    }
}
