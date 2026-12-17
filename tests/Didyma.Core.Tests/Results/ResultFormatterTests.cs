using Didyma.Core.Results;
using Xunit;

namespace Didyma.Core.Tests.Results;

public sealed class ResultFormatterTests
{
    private static readonly ResultTable Products = new(
        new[] { "Id", "Name", "Price", "Added" },
        new[] { "int", "nvarchar(50)", "decimal(18,2)", "datetime" },
        new[]
        {
            new string?[] { "1", "Chef's, \"Special\"", "10.50", "2024-01-02 10:00:00.000" },
            new string?[] { "2", null, null, null },
        });

    [Fact]
    public void Csv_quotes_only_what_needs_it_and_leaves_null_empty()
    {
        Assert.Equal(
            "Id,Name,Price,Added\r\n1,\"Chef's, \"\"Special\"\"\",10.50,2024-01-02 10:00:00.000\r\n2,,,",
            ResultFormatter.Csv(Products));
    }

    [Fact]
    public void Tsv_keeps_leading_zeros_long_numbers_and_formulas_as_text_for_excel()
    {
        var table = new ResultTable(new[] { "Code" }, new[] { "varchar(30)" }, new[]
        {
            new string?[] { "00123" }, new string?[] { "1234567890123456789" }, new string?[] { "=1+1" }, new string?[] { "42" }, new string?[] { "a\tb" },
        });

        Assert.Equal("Code\r\n=\"00123\"\r\n=\"1234567890123456789\"\r\n=\"=1+1\"\r\n42\r\n\"a\tb\"", ResultFormatter.TsvForExcel(table));
    }

    [Fact]
    public void Json_leaves_numbers_unquoted_and_nulls_null()
    {
        Assert.Equal(
            "[\n  {\"Id\": 1, \"Name\": \"Chef's, \\\"Special\\\"\", \"Price\": 10.50, \"Added\": \"2024-01-02 10:00:00.000\"},\n  {\"Id\": 2, \"Name\": null, \"Price\": null, \"Added\": null}\n]",
            ResultFormatter.Json(Products));
    }

    [Fact]
    public void Json_turns_bits_into_booleans_and_names_unnamed_columns()
    {
        var table = new ResultTable(new[] { "", "Active", "Active" }, new[] { "int", "bit", "bit" }, new[] { new string?[] { "7", "1", "0" } });

        Assert.Equal("[\n  {\"Column1\": 7, \"Active\": true, \"Active_2\": false}\n]", ResultFormatter.Json(table));
    }

    [Fact]
    public void Markdown_escapes_pipes_and_right_aligns_numbers()
    {
        var table = new ResultTable(new[] { "Id", "Note" }, new[] { "int", "varchar(10)" }, new[] { new string?[] { "1", "a|b" }, new string?[] { "2", null } });

        Assert.Equal("| Id | Note |\r\n| ---: | --- |\r\n| 1 | a\\|b |\r\n| 2 | NULL |", ResultFormatter.Markdown(table));
    }

    [Fact]
    public void In_list_is_distinct_skips_nulls_and_quotes_by_type()
    {
        var table = new ResultTable(new[] { "Id", "Code" }, new[] { "int", "varchar(5)" }, new[]
        {
            new string?[] { "1", "a" }, new string?[] { "1", "b'c" }, new string?[] { null, "a" },
        });

        Assert.Equal("IN (1, 'a', 'b''c')", ResultFormatter.InList(table));
    }

    [Theory]
    [InlineData("12.5", "decimal(9,2)", "12.5")]
    [InlineData("1.5E+20", "float", "1.5E+20")]
    [InlineData("x", "int", "N'x'")]
    [InlineData("Zoë", "nvarchar(20)", "N'Zoë'")]
    [InlineData("abc", "varchar(20)", "'abc'")]
    [InlineData("2024-01-02 10:00:00.000", "datetime", "'2024-01-02T10:00:00.000'")]
    [InlineData("2024-01-02", "date", "'2024-01-02'")]
    [InlineData("0x00FF", "varbinary(max)", "0x00FF")]
    [InlineData("6F9619FF-8B86-D011-B42D-00C04FC964FF", "uniqueidentifier", "'6F9619FF-8B86-D011-B42D-00C04FC964FF'")]
    [InlineData("<a/>", "xml", "N'<a/>'")]
    [InlineData("anything", null, "N'anything'")]
    public void Literals_follow_the_column_type(string value, string? type, string literal)
    {
        Assert.Equal(literal, ResultFormatter.SqlLiteral(value, type));
    }

    [Fact]
    public void Inserts_list_rows_with_typed_literals()
    {
        Assert.Equal(
            "INSERT INTO #Results ([Id], [Name], [Price], [Added])\r\nVALUES\r\n    (1, N'Chef''s, \"Special\"', 10.50, '2024-01-02T10:00:00.000'),\r\n    (2, NULL, NULL, NULL);",
            ResultFormatter.Inserts(Products, "#Results"));
    }

    [Fact]
    public void Inserts_start_a_new_statement_every_thousand_rows()
    {
        var rows = new string?[ResultFormatter.RowsPerInsert + 1][];
        for (var i = 0; i < rows.Length; i++) rows[i] = new string?[] { i.ToString() };

        var sql = ResultFormatter.Inserts(new ResultTable(new[] { "n" }, new[] { "int" }, rows), "#t");

        Assert.Equal(2, sql.Split("INSERT INTO").Length - 1);
        Assert.EndsWith("    (999);\r\n\r\nINSERT INTO #t ([n])\r\nVALUES\r\n    (1000);", sql);
    }

    [Fact]
    public void Temp_table_uses_the_result_types_and_fills_it()
    {
        var table = new ResultTable(new[] { "Id", "Ver", "" }, new[] { "int", "timestamp", null }, new[] { new string?[] { "1", "0x00000000000007D1", "x" } });

        Assert.Equal(
            "IF OBJECT_ID('tempdb..#Results') IS NOT NULL DROP TABLE #Results;\r\n\r\n" +
            "CREATE TABLE #Results\r\n(\r\n    [Id] int NULL,\r\n    [Ver] binary(8) NULL,\r\n    [Column3] nvarchar(max) NULL\r\n);\r\n\r\n" +
            "INSERT INTO #Results ([Id], [Ver], [Column3])\r\nVALUES\r\n    (1, 0x00000000000007D1, N'x');",
            ResultFormatter.TempTable(table, "#Results"));
    }

    [Fact]
    public void Empty_results_still_make_the_table()
    {
        var sql = ResultFormatter.TempTable(new ResultTable(new[] { "Id" }, new[] { "int" }, new string?[0][]), "#Results");

        Assert.EndsWith("[Id] int NULL\r\n);", sql);
    }
}
