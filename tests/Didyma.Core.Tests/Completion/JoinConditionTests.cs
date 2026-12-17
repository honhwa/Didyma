using System;
using System.Collections.Generic;
using System.Linq;
using Didyma.Core.Catalog;
using Didyma.Core.Completion;
using Didyma.Core.Matching;
using Xunit;

namespace Didyma.Core.Tests.Completion;

public class JoinConditionTests
{
    private static ColumnInfo C(string name, string type, bool identity = false) => new(name, type, !identity, identity, identity);

    private static readonly DatabaseCatalog Store = new("Store",
        new[]
        {
            new DbObject("dbo", "Sales", ObjectKind.Table, new[]
            {
                C("SaleId", "BIGINT", identity: true), C("Barcode", "NVARCHAR(21)"), C("IsActive", "BIT"),
                C("CreatedUserId", "INT"), C("CreatedTime", "DATETIME2(7)"),
            }),
            new DbObject("dbo", "Stock", ObjectKind.Table, new[]
            {
                C("StockId", "INT", identity: true), C("Barcode", "NVARCHAR(50)"), C("IsActive", "BIT"), C("CreatedUserId", "INT"),
            }),
            new DbObject("dbo", "Orders", ObjectKind.Table, new[] { C("OrderId", "INT", identity: true), C("Note", "NVARCHAR(MAX)") }),
            new DbObject("dbo", "OrderLines", ObjectKind.Table, new[] { C("OrderLineId", "INT", identity: true), C("OrderId", "INT"), C("Note", "NVARCHAR(MAX)") }),
        },
        Array.Empty<ForeignKey>());

    private sealed class StoreOnly : ICatalogSource
    {
        public IReadOnlyList<string>? Databases => new[] { "Store" };
        public IReadOnlyList<string>? LinkedServers => Array.Empty<string>();
        public DatabaseCatalog? GetDatabase(string name) => name == "Store" ? Store : null;
        public IReadOnlyList<string>? GetLinkedDatabases(string server) => null;
        public DatabaseCatalog? GetLinkedDatabase(string server, string database) => null;
        public IReadOnlyList<ColumnInfo>? GetLinkedColumns(string server, string database, string schema, string table) => null;
    }

    private static CompletionList Complete(string sql)
    {
        var caret = sql.IndexOf('|');
        return CompletionEngine.Complete(sql.Remove(caret, 1), caret, new StoreOnly(), "Store");
    }

    private static string[] Conditions(string sql) =>
        Complete(sql).Items.Where(i => i.Kind == CandidateKind.Join).Select(i => i.InsertText).ToArray();

    private static string Best(CompletionList list) => list.Items
        .Where(i => NameMatcher.Score(list.Context.Prefix, i.FilterText) > 0)
        .OrderByDescending(i => NameMatcher.Score(list.Context.Prefix, i.FilterText))
        .ThenBy(i => i.Priority).First().InsertText;

    [Theory]
    [InlineData("select * from dbo.Sales AS S\ninner join dbo.Stock AS ST ON |")]
    [InlineData("select * from dbo.Sales AS S inner join dbo.Stock AS ST on ST.Barcode = S.Barcode and |")]
    public void After_on_the_columns_that_match_are_offered_as_whole_conditions(string sql) =>
        // Flags, dates, audit columns and two identities are no join keys.
        Assert.Equal(new[] { "ST.Barcode = S.Barcode" }, Conditions(sql));

    [Fact]
    public void Conditions_lead_the_list_and_filter_by_the_column()
    {
        var list = Complete("select * from dbo.Sales AS S inner join dbo.Stock AS ST ON bar|");
        Assert.Equal("ST.Barcode = S.Barcode", Best(list));
    }

    [Fact]
    public void Plural_table_names_are_found_by_their_id_column()
    {
        var list = Complete("select * from dbo.Orders AS O join dbo.OrderLines AS OL on |");
        var condition = Assert.Single(list.Items, i => i.Kind == CandidateKind.Join);
        Assert.Equal(("OL.OrderId = O.OrderId", "naming"), (condition.InsertText, condition.Detail));
    }

    [Fact]
    public void No_conditions_outside_on()
    {
        Assert.Empty(Conditions("select * from dbo.Sales AS S inner join dbo.Stock AS ST on ST.Barcode = S.Barcode where |"));
        Assert.Empty(Conditions("select * from dbo.Sales AS S where |"));
    }

    [Theory]
    [InlineData("select * from dbo.Sales AS S join dbo.Stock AS ST on S.Barcode = |", "ST.Barcode")]
    [InlineData("select * from dbo.Sales AS S join dbo.Stock AS ST on S.Barcode = ST.|", "Barcode")]
    [InlineData("select * from dbo.Sales AS S join dbo.Stock AS ST on S.Barcode <> |", "ST.Barcode")]
    public void After_a_comparison_the_same_column_of_the_other_table_comes_first(string sql, string expected) =>
        Assert.Equal(expected, Best(Complete(sql)));
}
