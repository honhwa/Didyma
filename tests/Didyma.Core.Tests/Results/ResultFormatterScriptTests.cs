using System;
using Didyma.Core.Results;
using Xunit;

namespace Didyma.Core.Tests.Results;

public sealed class ResultFormatterScriptTests
{
    private static readonly ResultTable Products = new(
        new[] { "Id", "Name", "Price" },
        new[] { "int", "nvarchar(50)", "decimal(9,2)" },
        new[]
        {
            new string?[] { "1", "Chef's knife", "10.50" },
            new string?[] { "2", null, "3.00" },
            new string?[] { "1", "Chef's knife", "10.50" },
        });

    [Fact]
    public void Updates_set_every_column_but_the_first_and_match_on_the_first()
    {
        Assert.Equal(
            "UPDATE [dbo].[Product] SET [Name] = N'Chef''s knife', [Price] = 10.50 WHERE [Id] = 1;\r\n" +
            "UPDATE [dbo].[Product] SET [Name] = NULL, [Price] = 3.00 WHERE [Id] = 2;\r\n" +
            "UPDATE [dbo].[Product] SET [Name] = N'Chef''s knife', [Price] = 10.50 WHERE [Id] = 1;",
            ResultFormatter.Updates(Products, "[dbo].[Product]"));
    }

    [Fact]
    public void Updates_match_a_null_key_with_is_null()
    {
        var table = new ResultTable(new[] { "Code", "Name" }, new[] { "varchar(5)", "varchar(10)" }, new[] { new string?[] { null, "x" } });

        Assert.Equal("UPDATE t SET [Name] = 'x' WHERE [Code] IS NULL;", ResultFormatter.Updates(table, "t"));
    }

    [Fact]
    public void Updates_need_a_column_to_set()
    {
        var table = new ResultTable(new[] { "Id" }, new[] { "int" }, new[] { new string?[] { "1" } });

        Assert.Throws<ArgumentException>(() => ResultFormatter.Updates(table, "t"));
    }

    [Fact]
    public void Where_in_takes_the_first_columns_distinct_values_and_nulls()
    {
        var table = new ResultTable(new[] { "Code", "Name" }, new[] { "varchar(5)", "int" }, new[]
        {
            new string?[] { "a", "1" }, new string?[] { "b'c", "2" }, new string?[] { "a", "3" }, new string?[] { null, "4" },
        });

        Assert.Equal("WHERE [Code] IN ('a', 'b''c') OR [Code] IS NULL", ResultFormatter.WhereIn(table));
    }

    [Fact]
    public void Where_in_with_only_nulls_is_an_is_null()
    {
        var table = new ResultTable(new[] { "Id" }, new[] { "int" }, new[] { new string?[] { null } });

        Assert.Equal("WHERE [Id] IS NULL", ResultFormatter.WhereIn(table));
    }

    [Fact]
    public void Where_rows_gives_one_condition_per_distinct_row()
    {
        Assert.Equal(
            "WHERE ([Id] = 1 AND [Name] = N'Chef''s knife' AND [Price] = 10.50)\r\n   OR ([Id] = 2 AND [Name] IS NULL AND [Price] = 3.00)",
            ResultFormatter.WhereRows(Products));
    }
}
