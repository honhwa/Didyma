using System;
using System.Data.SqlTypes;
using Didyma.Core.Results;
using Xunit;

namespace Didyma.Core.Tests.Results;

public sealed class CellValueParserTests
{
    [Fact]
    public void Each_type_comes_back_as_its_value()
    {
        Assert.Equal(DBNull.Value, CellValueParser.Parse(null, "int"));
        Assert.Equal(-9_000_000_000L, CellValueParser.Parse("-9000000000", "bigint"));
        Assert.Equal(42, CellValueParser.Parse("42", "int"));
        Assert.Equal((short)-7, CellValueParser.Parse("-7", "smallint"));
        Assert.Equal((byte)255, CellValueParser.Parse("255", "tinyint"));
        Assert.Equal(true, CellValueParser.Parse("1", "bit"));
        Assert.Equal(false, CellValueParser.Parse("0", "bit"));
        Assert.Equal(new SqlDecimal(-12.50m), CellValueParser.Parse("-12.50", "decimal(18,2)"));
        Assert.Equal(1234.5600m, CellValueParser.Parse("1234.5600", "money"));
        Assert.Equal(1.5e20, CellValueParser.Parse("1.5E+20", "float"));
        Assert.Equal(0.1f, CellValueParser.Parse("0.1", "real"));
        Assert.Equal(new DateTime(2024, 1, 31), CellValueParser.Parse("2024-01-31", "date"));
        Assert.Equal(new DateTime(2024, 1, 31, 13, 45, 10, 123), CellValueParser.Parse("2024-01-31 13:45:10.123", "datetime"));
        Assert.Equal(new DateTime(2024, 1, 31, 13, 45, 10).AddTicks(1234567), CellValueParser.Parse("2024-01-31 13:45:10.1234567", "datetime2(7)"));
        Assert.Equal(new DateTime(2024, 1, 31, 13, 45, 0), CellValueParser.Parse("2024-01-31 13:45:00", "smalldatetime"));
        Assert.Equal(new DateTimeOffset(2024, 1, 31, 13, 45, 10, TimeSpan.FromHours(3)).AddTicks(1234567), CellValueParser.Parse("2024-01-31 13:45:10.1234567 +03:00", "datetimeoffset(7)"));
        Assert.Equal(new TimeSpan(0, 13, 45, 10).Add(TimeSpan.FromTicks(1234567)), CellValueParser.Parse("13:45:10.1234567", "time(7)"));
        Assert.Equal(Guid.Parse("6F9619FF-8B86-D011-B42D-00C04FC964FF"), CellValueParser.Parse("6F9619FF-8B86-D011-B42D-00C04FC964FF", "uniqueidentifier"));
        Assert.Equal(new byte[] { 0x0A, 0x1B, 0xFF }, CellValueParser.Parse("0x0A1BFF", "varbinary(max)"));
        Assert.Equal(Array.Empty<byte>(), CellValueParser.Parse("0x", "binary(8)"));
        Assert.Equal("Chef's knife", CellValueParser.Parse("Chef's knife", "nvarchar(50)"));
        Assert.Equal("<a/>", CellValueParser.Parse("<a/>", "xml"));
        Assert.Equal("anything", CellValueParser.Parse("anything", null));
    }

    [Fact]
    public void Decimals_beyond_net_decimal_keep_all_38_digits()
    {
        var value = Assert.IsType<SqlDecimal>(CellValueParser.Parse("12345678901234567890123456.1234567890", "decimal(38,10)"));

        Assert.Equal("12345678901234567890123456.1234567890", value.ToString());
    }

    [Theory]
    [InlineData("1,5", "decimal(18,2)")]
    [InlineData("1.000,5", "decimal(18,2)")]
    [InlineData("300", "tinyint")]
    [InlineData("31/01/2024", "date")]
    [InlineData("2024-01-31T13:45:10", "datetime")]
    [InlineData("0x0A1", "varbinary(10)")]
    [InlineData("0xZZ", "varbinary(10)")]
    [InlineData("yes", "bit")]
    public void Text_that_is_not_a_value_of_its_type_says_so(string text, string type)
    {
        var error = Assert.Throws<FormatException>(() => CellValueParser.Parse(text, type));
        Assert.Contains(text, error.Message);
    }

    [Fact]
    public void The_reader_hands_out_typed_rows_and_counts_them()
    {
        var rows = new[] { new string?[] { "1", "a" }, new string?[] { null, "b" } };
        using var reader = new GridDataReader(rows, new[] { "int", "nvarchar(10)" });

        Assert.Equal(2, reader.FieldCount);
        Assert.True(reader.Read());
        Assert.Equal(new object[] { 1, "a" }, new[] { reader.GetValue(0), reader.GetValue(1) });
        Assert.True(reader.Read());
        Assert.True(reader.IsDBNull(0));
        Assert.Equal(DBNull.Value, reader.GetValue(0));
        Assert.False(reader.Read());
        Assert.Equal(2, reader.RowsRead);
    }

    [Theory]
    [InlineData("Results", "#Results")]
    [InlineData("  #Orders ", "#Orders")]
    [InlineData("##Shared", "##Shared")]
    [InlineData("Order Lines", "[#Order Lines]")]
    [InlineData("#a]b", "[#a]]b]")]
    public void Temp_table_names_get_their_hash_and_brackets_where_needed(string typed, string expected) =>
        Assert.Equal(expected, ResultFormatter.TempTableName(typed));

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("##")]
    public void An_empty_temp_table_name_is_none(string typed) => Assert.Null(ResultFormatter.TempTableName(typed));

    [Fact]
    public void Creating_a_temp_table_drops_the_one_of_the_same_name_first()
    {
        var header = new ResultTable(new[] { "Id", "", "Id" }, new[] { "int", null, "timestamp" }, Array.Empty<string?[]>());

        Assert.Equal(
            "IF OBJECT_ID('tempdb..[#Year''s End]') IS NOT NULL DROP TABLE [#Year's End];\r\n\r\n" +
            "CREATE TABLE [#Year's End]\r\n(\r\n    [Id] int NULL,\r\n    [Column2] nvarchar(max) NULL,\r\n    [Id_2] binary(8) NULL\r\n);",
            ResultFormatter.CreateTempTable(header, ResultFormatter.TempTableName("Year's End")!));
    }
}
