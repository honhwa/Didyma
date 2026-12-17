using System;
using System.Collections.Generic;
using Didyma.Core.Catalog;
using Didyma.Core.Completion;
using Didyma.Core.Navigation;
using Xunit;

namespace Didyma.Core.Tests.Navigation;

public class SymbolFinderTests
{
    private sealed class Sales : ICatalogSource
    {
        public static readonly DatabaseCatalog Db = new("Sales",
            new[]
            {
                new DbObject("dbo", "Orders", ObjectKind.Table, new[]
                {
                    new ColumnInfo("OrderId", "INT", false, true, true),
                    new ColumnInfo("CustomerId", "INT", false, false, false),
                    new ColumnInfo("Total", "DECIMAL(18,2)", true, false, false),
                }),
                new DbObject("dbo", "Customer", ObjectKind.Table, new[]
                {
                    new ColumnInfo("CustomerId", "INT", false, true, true),
                    new ColumnInfo("Name", "NVARCHAR(100)", false, false, false),
                }),
            },
            Array.Empty<ForeignKey>());

        public IReadOnlyList<string>? Databases => new[] { "Sales" };
        public IReadOnlyList<string>? LinkedServers => Array.Empty<string>();
        public DatabaseCatalog? GetDatabase(string name) => name.Equals("Sales", StringComparison.OrdinalIgnoreCase) ? Db : null;
        public IReadOnlyList<string>? GetLinkedDatabases(string server) => null;
        public DatabaseCatalog? GetLinkedDatabase(string server, string database) => null;
        public IReadOnlyList<ColumnInfo>? GetLinkedColumns(string server, string database, string schema, string table) => null;
    }

    private const string Query = "SELECT O.Total, Name, GETDATE(), COALESCE(O.Total, 0) FROM dbo.Orders AS O JOIN dbo.Customer C ON C.CustomerId = O.CustomerId";

    private static SymbolInfo? At(string sql, string word, int occurrence = 0, string? database = "Sales")
    {
        var position = -1;
        for (var i = 0; i <= occurrence; i++) position = sql.IndexOf(word, position + 1, StringComparison.Ordinal);
        return SymbolFinder.At(sql, position, new Sales(), database);
    }

    [Fact]
    public void An_alias_is_its_table()
    {
        Assert.Equal("Orders", At(Query, "O.Total")!.Table!.Name);
        Assert.Equal("Customer", At(Query, "C ON")!.Table!.Name);
    }

    [Fact]
    public void A_table_name_is_its_table_even_with_its_schema()
    {
        Assert.Equal("Orders", At(Query, "Orders")!.Table!.Name);
    }

    [Fact]
    public void A_qualified_column_comes_from_the_aliased_table()
    {
        var info = At(Query, "Total")!;
        Assert.Equal(("Total", "DECIMAL(18,2)", true, "Orders"), (info.Column!.Name, info.Column.Type, info.Column.Nullable, info.ColumnOf!.Name));
        Assert.Equal(("CustomerId", "Customer"), (At(Query, "CustomerId")!.Column!.Name, At(Query, "CustomerId")!.ColumnOf!.Name));
    }

    [Fact]
    public void A_bare_column_is_found_in_the_query_tables()
    {
        Assert.Equal("Customer", At(Query, "Name")!.ColumnOf!.Name);
    }

    [Fact]
    public void Built_in_functions_show_even_when_they_are_keywords()
    {
        Assert.Equal("GETDATE", At(Query, "GETDATE")!.Function!.Name);
        Assert.Equal("COALESCE", At(Query, "COALESCE")!.Function!.Name);
    }

    [Theory]
    [InlineData("DECLARE @Total DECIMAL(18, 2) = 0;\nSELECT @total", "DECIMAL(18,2)")]
    [InlineData("CREATE PROCEDURE dbo.GetOrders @CustomerId INT, @From AS DATE AS\nSELECT @From", "DATE")]
    [InlineData("DECLARE @Rows TABLE (Id INT);\nSELECT * FROM @Rows", "TABLE")]
    public void A_variable_shows_its_declared_type(string sql, string type)
    {
        Assert.Equal(type, SymbolFinder.At(sql, sql.LastIndexOf('@') + 1, new Sales(), "Sales")!.VariableType);
    }

    [Fact]
    public void Nothing_is_shown_without_the_catalog_or_for_an_unknown_name()
    {
        Assert.Null(At(Query, "O.Total", database: null));
        Assert.Null(At("SELECT Nope FROM dbo.Orders", "Nope"));
        Assert.Null(At("SELECT @x", "@x"));
    }
}
