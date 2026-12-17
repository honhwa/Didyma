using System;
using System.Collections.Generic;
using System.Linq;
using Didyma.Core.Catalog;
using Didyma.Core.Completion;
using Didyma.Core.Expansion;
using Didyma.Core.Matching;
using Xunit;

namespace Didyma.Core.Tests.Completion;

public class CompletionOptionsTests
{
    private sealed class ShopOnly : ICatalogSource
    {
        public IReadOnlyList<string>? Databases => new[] { "Shop" };
        public IReadOnlyList<string>? LinkedServers => new[] { "LNK" };
        public DatabaseCatalog? GetDatabase(string name) => name == "Shop" ? JoinSuggesterTests.Shop() : null;
        public IReadOnlyList<string>? GetLinkedDatabases(string server) => new[] { "Remote" };
        public DatabaseCatalog? GetLinkedDatabase(string server, string database) => null;
        public IReadOnlyList<ColumnInfo>? GetLinkedColumns(string server, string database, string schema, string table) => null;
    }

    private static CompletionList Complete(string sql, CompletionOptions options)
    {
        var caret = sql.IndexOf('|');
        return CompletionEngine.Complete(sql.Remove(caret, 1), caret, new ShopOnly(), "Shop", options: options);
    }

    private static string Best(CompletionList list) => list.Items
        .Where(i => NameMatcher.Score(list.Context.Prefix, i.FilterText) > 0)
        .OrderByDescending(i => NameMatcher.Score(list.Context.Prefix, i.FilterText))
        .ThenBy(i => i.Priority).First().InsertText;

    [Fact]
    public void Lower_case_alias_without_as() =>
        Assert.Equal("dbo.ProductVariant pv", Best(Complete("select * from pv|", new CompletionOptions(UpperCaseAlias: false, AliasWithAs: false))));

    [Fact]
    public void No_alias_when_turned_off() =>
        Assert.Equal("dbo.ProductVariant", Best(Complete("select * from pv|", new CompletionOptions(AutoAlias: false))));

    [Fact]
    public void Joins_without_naming_keep_only_foreign_keys()
    {
        var joins = Complete("select * from dbo.ProductVariant AS PV join |", new CompletionOptions(JoinsByNaming: false))
            .Items.Where(i => i.Kind == CandidateKind.Join).ToList();
        Assert.Equal("dbo.Product AS P ON P.ProductId = PV.ProductId", Assert.Single(joins).InsertText);
    }

    [Fact]
    public void Linked_servers_can_be_hidden()
    {
        Assert.Contains(Complete("select * from |", CompletionOptions.Default).Items, i => i.Kind == CandidateKind.LinkedServer);
        Assert.DoesNotContain(Complete("select * from |", new CompletionOptions(LinkedServers: false)).Items, i => i.Kind == CandidateKind.LinkedServer);
    }

    [Fact]
    public void Tab_expansions_can_be_turned_off()
    {
        const string sql = "select * from dbo.Product";
        var caret = sql.IndexOf('*') + 1;
        Assert.NotNull(TabExpander.TryExpand(sql, caret, new ShopOnly(), "Shop"));
        Assert.Null(TabExpander.TryExpand(sql, caret, new ShopOnly(), "Shop", options: new TabOptions(Star: false)));
    }
}
