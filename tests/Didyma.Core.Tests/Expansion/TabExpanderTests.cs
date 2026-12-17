using System;
using System.Collections.Generic;
using Didyma.Core.Catalog;
using Didyma.Core.Completion;
using Didyma.Core.Expansion;
using Xunit;

namespace Didyma.Core.Tests.Expansion;

public class TabExpanderTests
{
    private sealed class OneDatabase : ICatalogSource
    {
        private readonly DatabaseCatalog _db;
        public OneDatabase(DatabaseCatalog db) => _db = db;
        public IReadOnlyList<string>? Databases => new[] { _db.Name };
        public IReadOnlyList<string>? LinkedServers => Array.Empty<string>();
        public DatabaseCatalog? GetDatabase(string name) => string.Equals(name, _db.Name, StringComparison.OrdinalIgnoreCase) ? _db : null;
        public IReadOnlyList<string>? GetLinkedDatabases(string server) => null;
        public DatabaseCatalog? GetLinkedDatabase(string server, string database) => null;
        public IReadOnlyList<ColumnInfo>? GetLinkedColumns(string server, string database, string schema, string table) => null;
    }

    private static readonly DatabaseCatalog Db = new("WideWorldImportersSales",
        new[]
        {
            new DbObject("product", "ChannelAttributes", ObjectKind.Table, new[]
            {
                new ColumnInfo("ChannelAttributeId", "INT", false, true, true),
                new ColumnInfo("ChannelCode", "NVARCHAR(20)", true, false, false),
                new ColumnInfo("AttributeName", "NVARCHAR(30)", false, false, false),
                new ColumnInfo("IsActive", "BIT", false, false, false),
                new ColumnInfo("CreatedTime", "DATETIME2(7)", false, false, false),
                new ColumnInfo("SysStartTime", "DATETIME2(7)", false, false, false, Insertable: false),
            }),
            new DbObject("dbo", "Color", ObjectKind.Table, new[]
            {
                new ColumnInfo("ColorId", "INT", false, false, true),
                new ColumnInfo("Name", "VARCHAR(50)", false, false, false),
            }),
        },
        Array.Empty<ForeignKey>());

    /// <summary>Applies the expansion at the "|" marker and returns the new text with "|" at the new caret.</summary>
    private static string? Expand(string sql)
    {
        var caret = sql.IndexOf('|');
        var text = sql.Remove(caret, 1);
        var edit = TabExpander.TryExpand(text, caret, new OneDatabase(Db), "WideWorldImportersSales");
        if (edit is null) return null;
        var result = text.Remove(edit.Start, edit.Length).Insert(edit.Start, edit.NewText);
        return result.Insert(edit.SelectionStart, "|");
    }

    [Fact]
    public void Star_expands_to_the_aliased_columns_aligned_under_the_star()
    {
        Assert.Equal(
            "select sca.ChannelAttributeId,\n" +
            "       sca.ChannelCode,\n" +
            "       sca.AttributeName,\n" +
            "       sca.IsActive,\n" +
            "       sca.CreatedTime,\n" +
            "       sca.SysStartTime| from product.ChannelAttributes as sca",
            Expand("select *| from product.ChannelAttributes as sca"));
    }

    [Fact]
    public void Short_lists_stay_on_one_line_and_an_unaliased_single_table_is_not_prefixed()
    {
        Assert.Equal("SELECT ColorId, Name| FROM dbo.Color", Expand("SELECT |* FROM dbo.Color"));
    }

    [Fact]
    public void Alias_star_expands_only_that_table()
    {
        Assert.Equal("SELECT C.ColorId, C.Name|, P.x FROM dbo.Color C JOIN dbo.Nope P ON 1 = 1",
            Expand("SELECT C.*|, P.x FROM dbo.Color C JOIN dbo.Nope P ON 1 = 1"));
    }

    [Fact]
    public void Star_uses_only_its_own_statement()
    {
        var expanded = Expand("select *| from dbo.Color c\nWHERE c.Name = 'x'\n\nSELECT * FROM product.ChannelAttributes AS sca");
        Assert.StartsWith("select c.ColorId, c.Name| from dbo.Color c", expanded);
    }

    [Theory]
    [InlineData("select top 10 *| from dbo.Color", "select top 10 ColorId, Name| from dbo.Color")]
    [InlineData("select top (5) *| from dbo.Color", "select top (5) ColorId, Name| from dbo.Color")]
    [InlineData("select distinct *| from dbo.Color", "select distinct ColorId, Name| from dbo.Color")]
    [InlineData("select 1 as x, *| from dbo.Color", "select 1 as x, ColorId, Name| from dbo.Color")]
    public void Star_after_top_distinct_or_a_select_comma(string sql, string expected) => Assert.Equal(expected, Expand(sql));

    [Theory]
    [InlineData("select count(*|) from dbo.Color")]
    [InlineData("select 2 *| 3 from dbo.Color")]
    [InlineData("select *| from dbo.Unknown")]
    public void Not_a_select_list_star_or_unknown_table(string sql) => Assert.Null(Expand(sql));

    [Fact]
    public void Insert_into_expands_to_a_column_and_values_template()
    {
        Assert.Equal(
            "INSERT INTO WideWorldImportersSales.product.ChannelAttributes\n" +
            "(\n" +
            "    ChannelCode,\n" +
            "    AttributeName,\n" +
            "    IsActive,\n" +
            "    CreatedTime\n" +
            ")\n" +
            "VALUES\n" +
            "(\n" +
            "    |NULL,      -- ChannelCode NVARCHAR(20)\n" +
            "    N'',       -- AttributeName NVARCHAR(30)\n" +
            "    0,         -- IsActive BIT\n" +
            "    GETDATE()  -- CreatedTime DATETIME2(7)\n" +
            ");",
            Expand("INSERT INTO WideWorldImportersSales.product.ChannelAttributes|"));
    }

    [Fact]
    public void Insert_template_keeps_the_line_indent_and_works_without_into()
    {
        var expanded = Expand("  insert dbo.Color |");
        Assert.StartsWith("  insert dbo.Color\n  (\n      ColorId,\n      Name\n  )\n  VALUES\n  (\n      |0,  -- ColorId INT\n", expanded);
    }

    [Theory]
    [InlineData("INSERT INTO dbo.Color (ColorId)|")]
    [InlineData("INSERT INTO dbo.Color| (ColorId) VALUES (1)")]
    [InlineData("INSERT INTO dbo.Unknown|")]
    [InlineData("SELECT * FROM dbo.Color|")]
    public void Insert_template_only_for_a_bare_known_target(string sql) => Assert.Null(Expand(sql));
}
