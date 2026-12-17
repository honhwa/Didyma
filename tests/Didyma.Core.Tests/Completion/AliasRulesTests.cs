using System;
using System.Collections.Generic;
using System.Linq;
using Didyma.Core.Catalog;
using Didyma.Core.Completion;
using Didyma.Core.Matching;
using Xunit;

namespace Didyma.Core.Tests.Completion;

public class AliasRulesTests
{
    [Theory]
    [InlineData("SalesOrderHeader=SOH; *History=H; Log*=", "dbo", "SalesOrderHeader", "SOH")]
    [InlineData("SalesOrderHeader=SOH; *History=H; Log*=", "dbo", "PriceHistory", "H")]
    [InlineData("SalesOrderHeader=SOH; *History=H; Log*=", "dbo", "LogEntries", "")]
    [InlineData("SalesOrderHeader=SOH; *History=H; Log*=", "dbo", "Product", null)]
    [InlineData("sales.Orders=SO; Orders=O", "sales", "Orders", "SO")]
    [InlineData("sales.Orders=SO; Orders=O", "dbo", "Orders", "O")]
    [InlineData("Bad Alias=has space; Orders=O", "dbo", "Orders", "O")]
    public void The_first_matching_rule_wins(string rules, string schema, string table, string? alias) =>
        Assert.Equal(alias, AliasRules.Parse(rules).Find(schema, table));

    [Fact]
    public void A_rule_alias_in_use_is_numbered()
    {
        var rules = AliasRules.Parse("Orders=ORD");
        Assert.Equal("ORD2", AliasGenerator.Create("Orders", new[] { "ord" }, rules: rules, schema: "dbo"));
    }

    private sealed class ShopOnly : ICatalogSource
    {
        public IReadOnlyList<string>? Databases => new[] { "Shop" };
        public IReadOnlyList<string>? LinkedServers => Array.Empty<string>();
        public DatabaseCatalog? GetDatabase(string name) => name == "Shop" ? JoinSuggesterTests.Shop() : null;
        public IReadOnlyList<string>? GetLinkedDatabases(string server) => null;
        public DatabaseCatalog? GetLinkedDatabase(string server, string database) => null;
        public IReadOnlyList<ColumnInfo>? GetLinkedColumns(string server, string database, string schema, string table) => null;
    }

    private static CompletionList Complete(string sql, string rules)
    {
        var caret = sql.IndexOf('|');
        return CompletionEngine.Complete(sql.Remove(caret, 1), caret, new ShopOnly(), "Shop", options: new CompletionOptions(AliasRuleText: rules));
    }

    [Fact]
    public void Picked_tables_and_joins_follow_the_rules()
    {
        var list = Complete("select * from Produ|", "Product=PRD; ProductVariant=");
        Assert.Contains(list.Items, i => i.InsertText == "dbo.Product AS PRD");
        Assert.Contains(list.Items, i => i.InsertText == "dbo.ProductVariant");

        var joins = Complete("select * from dbo.ProductVariant AS V join |", "Product=PRD").Items.Where(i => i.Kind == CandidateKind.Join);
        Assert.Contains(joins, j => j.InsertText == "dbo.Product AS PRD ON PRD.ProductId = V.ProductId");

        var bare = Complete("select * from dbo.ProductVariant AS V join |", "Product=").Items.Where(i => i.Kind == CandidateKind.Join);
        Assert.Contains(bare, j => j.InsertText == "dbo.Product ON Product.ProductId = V.ProductId");
    }
}
