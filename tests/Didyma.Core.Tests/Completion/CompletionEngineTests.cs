using System;
using System.Collections.Generic;
using System.Linq;
using Didyma.Core.Catalog;
using Didyma.Core.Completion;
using Didyma.Core.Matching;
using Didyma.Core.Parsing;
using Xunit;

namespace Didyma.Core.Tests.Completion;

public class CompletionEngineTests
{
    private const string Linked = @"LNK\SQL01";

    private sealed class FakeCatalog : ICatalogSource
    {
        public Dictionary<string, DatabaseCatalog?> Dbs { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, IReadOnlyList<string>?> LinkedDbs { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, DatabaseCatalog?> LinkedCatalogs { get; } = new(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyList<string>? Databases => Dbs.Keys.ToList();
        public IReadOnlyList<string>? LinkedServers => LinkedDbs.Keys.ToList();
        public DatabaseCatalog? GetDatabase(string name) => Dbs.TryGetValue(name, out var db) ? db : null;
        public IReadOnlyList<string>? GetLinkedDatabases(string server) => LinkedDbs.TryGetValue(server, out var dbs) ? dbs : null;
        public DatabaseCatalog? GetLinkedDatabase(string server, string database) => LinkedCatalogs.TryGetValue(server + "|" + database, out var db) ? db : null;
        public IReadOnlyList<ColumnInfo>? GetLinkedColumns(string server, string database, string schema, string table) =>
            new[] { new ColumnInfo("Sku", "VARCHAR(50)", false, false, false) };
    }

    private static FakeCatalog Catalog()
    {
        var catalog = new FakeCatalog();
        catalog.Dbs["Shop"] = JoinSuggesterTests.Shop();
        catalog.Dbs["WideWorldImportersSales"] = JoinSuggesterTests.Shop("WideWorldImportersSales");
        catalog.Dbs["XYEcomStoreFront"] = new DatabaseCatalog("XYEcomStoreFront", Array.Empty<DbObject>(), Array.Empty<ForeignKey>());
        catalog.LinkedDbs[Linked] = new[] { "IntegrationHub" };
        catalog.LinkedCatalogs[Linked + "|IntegrationHub"] = new DatabaseCatalog("IntegrationHub",
            new[] { new DbObject("dbo", "SkuMap", ObjectKind.Table, Array.Empty<ColumnInfo>()) }, Array.Empty<ForeignKey>());
        return catalog;
    }

    private static CompletionList Complete(string sql, ICatalogSource? catalog = null, string? windowDb = "Shop", CompletionOptions? options = null)
    {
        var caret = sql.IndexOf('|');
        return CompletionEngine.Complete(sql.Remove(caret, 1), caret, catalog ?? Catalog(), windowDb, options: options);
    }

    /// <summary>The item the list would preselect: best match first, then priority, as the editor's item manager does.</summary>
    private static CompletionCandidate Best(CompletionList list) =>
        list.Items
            .Where(i => i.Kind != CandidateKind.Loading && NameMatcher.Score(list.Context.Prefix, i.FilterText) > 0)
            .OrderByDescending(i => NameMatcher.Score(list.Context.Prefix, i.FilterText))
            .ThenBy(i => i.Priority)
            .First();

    [Fact]
    public void Initials_pick_the_database_and_reopen_the_list()
    {
        var best = Best(Complete("select * from WWIS|"));
        Assert.Equal(CandidateKind.Database, best.Kind);
        Assert.Equal("WideWorldImportersSales.", best.InsertText);
        Assert.True(best.Retrigger);
    }

    [Fact]
    public void Tables_of_the_current_database_get_schema_and_upper_case_alias()
    {
        var best = Best(Complete("select * from pv|"));
        Assert.Equal("dbo.ProductVariant AS PV", best.InsertText);
        Assert.Equal("dbo", best.Detail);
        Assert.NotNull(best.Object);
    }

    [Theory]
    [InlineData("select * from WideWorldImportersSales.Pro|", "dbo.Product AS P")]
    [InlineData("select * from WideWorldImportersSales.dbo.Pro|", "Product AS P")]
    [InlineData("select * from WideWorldImportersSales..Pro|", "Product AS P")]
    [InlineData("select * from dbo.Pro|", "Product AS P")]
    [InlineData("select * from [User|", "dbo.[User] AS U")]
    public void Qualified_names_insert_only_what_is_missing(string sql, string insert) =>
        Assert.Equal(insert, Best(Complete(sql)).InsertText);

    [Theory]
    [InlineData("insert into Pro|", "dbo.Product")]
    [InlineData("update Pro|", "dbo.Product")]
    [InlineData("select * from Pro| p where p.Name = ''", "dbo.Product")]
    [InlineData("select * from Pro| as x", "dbo.Product")]
    public void No_alias_where_sql_forbids_it_or_one_is_already_there(string sql, string insert) =>
        Assert.Equal(insert, Best(Complete(sql)).InsertText);

    [Fact]
    public void Alias_avoids_aliases_already_in_the_batch()
    {
        var best = Best(Complete("select * from dbo.Color AS P, Pro|"));
        Assert.Equal("dbo.Product AS P2", best.InsertText);
    }

    [Fact]
    public void Use_above_the_caret_sets_the_current_database()
    {
        var catalog = Catalog();
        catalog.Dbs["Shop"] = new DatabaseCatalog("Shop", Array.Empty<DbObject>(), Array.Empty<ForeignKey>());
        var best = Best(Complete("use WideWorldImportersSales\nselect * from pv|", catalog));
        Assert.Equal("dbo.ProductVariant AS PV", best.InsertText);
    }

    [Fact]
    public void Join_offers_whole_clauses_first()
    {
        var list = Complete("select * from dbo.ProductVariant AS PV join |");
        var first = Best(list);
        Assert.Equal(CandidateKind.Join, first.Kind);
        Assert.Equal("dbo.Product AS P ON P.ProductId = PV.ProductId", first.InsertText);
        Assert.Equal("Product AS P ON P.ProductId = PV.ProductId", first.DisplayText);
        Assert.Contains(list.Items, i => i.InsertText == "dbo.[User] AS U ON U.UserId = PV.CreatedUserId");
        Assert.Contains(list.Items, i => i.Kind == CandidateKind.Table && i.InsertText == "dbo.Color AS C");
    }

    [Fact]
    public void Join_from_another_database_keeps_the_database_name()
    {
        var first = Best(Complete("select * from WideWorldImportersSales.dbo.ProductVariant PV join |"));
        Assert.Equal("WideWorldImportersSales.dbo.Product AS P ON P.ProductId = PV.ProductId", first.InsertText);
    }

    [Fact]
    public void Alias_dot_lists_columns_in_table_order_even_when_defined_after_the_caret()
    {
        var list = Complete("select PV.| from dbo.ProductVariant AS PV");
        Assert.Equal(new[] { "ProductVariantId", "ProductId", "ColorId", "CreatedUserId" },
            list.Items.OrderBy(i => i.Priority).Select(i => i.InsertText));
    }

    [Fact]
    public void Columns_get_the_alias_of_their_table()
    {
        var one = Complete("select * from dbo.Color AS C\nwhere |");
        Assert.Contains(one.Items, i => i.Kind == CandidateKind.Column && i.InsertText == "C.ColorId");
        Assert.Contains(one.Items, i => i.Kind == CandidateKind.Alias && i.InsertText == "C." && i.Retrigger);

        var two = Complete("select | from dbo.Color AS C join dbo.Product AS P on 1 = 1");
        Assert.Contains(two.Items, i => i.Kind == CandidateKind.Column && i.InsertText == "C.ColorId");
        Assert.Contains(two.Items, i => i.Kind == CandidateKind.Column && i.InsertText == "P.ProductId");
    }

    [Fact]
    public void Column_items_carry_their_column_for_the_info_box()
    {
        var catalog = Catalog();
        var colorId = catalog.Dbs["Shop"]!.Find("dbo", "Color")!.Columns.First(c => c.Name == "ColorId");
        var item = Complete("select * from dbo.Color AS C\nwhere |", catalog).Items.First(i => i.Kind == CandidateKind.Column && i.InsertText == "C.ColorId");
        Assert.Same(colorId, item.Column);
    }

    [Theory]
    [InlineData("select * from dbo.Color where |")]
    [InlineData("select * from dbo.Color AS Color where |")]
    public void Columns_of_one_table_without_an_alias_stay_bare(string sql) =>
        Assert.Contains(Complete(sql).Items, i => i.Kind == CandidateKind.Column && i.InsertText == "ColorId");

    [Fact]
    public void Columns_stay_bare_when_qualifying_is_turned_off() =>
        Assert.Contains(Complete("select * from dbo.Color AS C where |", options: new CompletionOptions(QualifyColumns: false)).Items,
            i => i.Kind == CandidateKind.Column && i.InsertText == "ColorId");

    [Fact]
    public void Only_shared_column_names_get_an_alias_when_asked()
    {
        var list = Complete("select | from dbo.Color AS C join dbo.Product AS P on 1 = 1", options: new CompletionOptions(QualifyOnlyAmbiguous: true)).Items;
        Assert.Contains(list, i => i.Kind == CandidateKind.Column && i.InsertText == "ColorId");
        Assert.Contains(list, i => i.Kind == CandidateKind.Column && i.InsertText == "ProductId");
        Assert.Contains(list, i => i.Kind == CandidateKind.Column && i.InsertText == "C.Name");
        Assert.Contains(list, i => i.Kind == CandidateKind.Column && i.InsertText == "P.Name");
    }

    [Fact]
    public void Tables_of_other_statements_in_the_batch_are_not_in_scope()
    {
        var list = Complete("select * from dbo.Product AS P\nselect * from dbo.Color AS C where |");
        Assert.DoesNotContain(list.Items, i => i.Kind is CandidateKind.Column or CandidateKind.Alias && i.InsertText.StartsWith("P", StringComparison.Ordinal));
        Assert.Contains(list.Items, i => i.InsertText == "C.ColorId");

        // Nor do they take an alias away.
        Assert.Equal("dbo.Product AS P", Best(Complete("select * from dbo.Color AS P;\nselect * from Pro|")).InsertText);
    }

    [Theory]
    [InlineData("select * from dbo.Color AS C where C.ColorId = 1\n\nselect * from dbo.Product AS P\nwhere Nam|")]
    [InlineData("select * from dbo.Product AS P\nwhere Nam|\n\nselect * from dbo.Color AS C where C.Name = ''")]
    public void Only_the_query_being_written_gives_columns(string sql)
    {
        var list = Complete(sql);
        Assert.Equal("P.Name", Best(list).InsertText);
        Assert.DoesNotContain(list.Items, i => i.Kind is CandidateKind.Column or CandidateKind.Alias && i.InsertText.StartsWith("C", StringComparison.Ordinal));
    }
    [Fact]
    public void A_subquery_reaches_the_aliases_of_its_outer_query()
    {
        var list = Complete("select * from dbo.Product AS P where exists (select 1 from dbo.Color AS C where C.ColorId = P.|)");
        Assert.Contains(list.Items, i => i.InsertText == "ProductId");
    }

    [Theory]
    [InlineData("update P set P.| from dbo.Product AS P", "Name")]
    [InlineData("update dbo.Product set |", "ProductId")]
    [InlineData("delete from dbo.Product where |", "ProductId")]
    [InlineData("insert into dbo.Product (|", "ProductId")]
    public void Statements_other_than_select_have_their_tables(string sql, string column) =>
        Assert.Contains(Complete(sql).Items, i => i.Kind == CandidateKind.Column && i.InsertText == column);

    [Theory]
    [InlineData("select * from dbo.Color AS C WITH (N|")]
    [InlineData("select * from dbo.Color with (|")]
    [InlineData("select * from dbo.Color AS C with (nolock, R|")]
    public void Table_hints_are_offered_inside_with(string sql)
    {
        var list = Complete(sql);
        Assert.Contains(list.Items, i => i.Kind == CandidateKind.Hint && i.InsertText == "NOLOCK");
        Assert.All(list.Items, i => Assert.Equal(CandidateKind.Hint, i.Kind));
    }

    [Fact]
    public void After_an_alias_the_next_clause_and_nolock_are_offered()
    {
        var list = Complete("select * from dbo.Color AS C w|");
        Assert.Equal(ClauseKind.AfterTable, list.Context.Clause);
        Assert.Contains(list.Items, i => i.InsertText == "WITH (NOLOCK)");
        Assert.Contains(list.Items, i => i.InsertText == "WHERE ");
        Assert.Contains(list.Items, i => i.InsertText == "LEFT JOIN " && i.Retrigger);

        Assert.Equal(ClauseKind.AfterTable, Complete("select * from dbo.Color with (nolock) w|").Context.Clause);
        Assert.DoesNotContain(Complete("delete C from dbo.Color AS C w|").Items, i => i.InsertText == "WITH (NOLOCK)");
    }

    [Fact]
    public void Nolock_is_added_to_tables_of_a_select_when_asked()
    {
        var options = new CompletionOptions(AddNoLock: true);
        Assert.Equal("dbo.ProductVariant AS PV WITH (NOLOCK)", Best(Complete("select * from pv|", options: options)).InsertText);
        Assert.Equal("dbo.Product AS P WITH (NOLOCK) ON P.ProductId = PV.ProductId",
            Best(Complete("select * from dbo.ProductVariant AS PV join |", options: options)).InsertText);
        Assert.Equal("dbo.ProductVariant", Best(Complete("update pv|", options: options)).InsertText);
        Assert.Equal("dbo.SkuMap AS SM", Best(Complete("select * from [LNK\\SQL01].IntegrationHub.sm|", options: options)).InsertText);
    }

    [Fact]
    public void A_database_can_be_inserted_without_its_dot()
    {
        var best = Best(Complete("select * from WWIS|", options: new CompletionOptions(DotAfterContainer: false)));
        Assert.Equal("WideWorldImportersSales", best.InsertText);
        Assert.False(best.Retrigger);
    }

    [Fact]
    public void Linked_server_databases_are_found_by_initials_and_drilled_into()
    {
        var top = Complete("select * from IH|");
        Assert.Contains(top.Items, i => i.Kind == CandidateKind.Database && i.InsertText == "[LNK\\SQL01].IntegrationHub.");
        Assert.Equal("[LNK\\SQL01].IntegrationHub.", Best(top).InsertText);

        var inside = Complete("select * from [LNK\\SQL01].IntegrationHub.|");
        Assert.Contains(inside.Items, i => i.InsertText == "dbo.SkuMap AS SM");

        var columns = Complete("select SM.| from [LNK\\SQL01].IntegrationHub.dbo.SkuMap AS SM");
        Assert.Equal("Sku", Assert.Single(columns.Items).InsertText);
    }

    [Theory]
    [InlineData("use WWIS|", "WideWorldImportersSales")]
    [InlineData("use |", "WideWorldImportersSales")]
    [InlineData("USE [XYEc|", "XYEcomStoreFront")]
    public void Use_lists_databases_by_initials(string sql, string expected)
    {
        var list = Complete(sql);
        Assert.All(list.Items, i => Assert.Equal(CandidateKind.Database, i.Kind));
        Assert.Contains(list.Items, i => i.InsertText == expected && !i.Retrigger);
        if (list.Context.Prefix.Length > 0) Assert.Equal(expected, Best(list).InsertText);
    }

    [Fact]
    public void Shows_a_loading_item_while_the_catalog_loads()
    {
        var catalog = Catalog();
        catalog.Dbs["Shop"] = null;
        var list = Complete("select * from Pro|", catalog);
        var loading = Assert.Single(list.Items, i => i.Kind == CandidateKind.Loading);
        Assert.Equal("Pro", loading.InsertText); // committing it changes nothing
        Assert.Contains(list.Items, i => i.Kind == CandidateKind.Database);
    }

    [Theory]
    [InlineData("select 'from Pro|'")]
    [InlineData("-- from Pro|")]
    [InlineData("select * from dbo.Product |")]
    public void Nothing_where_no_list_belongs(string sql) => Assert.Empty(Complete(sql).Items);
}
