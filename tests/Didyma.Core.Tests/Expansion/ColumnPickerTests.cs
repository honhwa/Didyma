using System;
using System.Collections.Generic;
using System.Linq;
using Didyma.Core.Catalog;
using Didyma.Core.Completion;
using Didyma.Core.Expansion;
using Xunit;

namespace Didyma.Core.Tests.Expansion;

public class ColumnPickerTests
{
    /// <summary>One database, or (with no database) a server whose catalog is still loading.</summary>
    private sealed class Catalog : ICatalogSource
    {
        private readonly DatabaseCatalog? _db;
        public Catalog(DatabaseCatalog? db) => _db = db;
        public IReadOnlyList<string>? Databases => _db is null ? null : new[] { _db.Name };
        public IReadOnlyList<string>? LinkedServers => Array.Empty<string>();
        public DatabaseCatalog? GetDatabase(string name) => _db is not null && string.Equals(name, _db.Name, StringComparison.OrdinalIgnoreCase) ? _db : null;
        public IReadOnlyList<string>? GetLinkedDatabases(string server) => null;
        public DatabaseCatalog? GetLinkedDatabase(string server, string database) => null;
        public IReadOnlyList<ColumnInfo>? GetLinkedColumns(string server, string database, string schema, string table) => null;
    }

    private static readonly DatabaseCatalog Sales = new("Sales",
        new[]
        {
            new DbObject("dbo", "Orders", ObjectKind.Table, new[]
            {
                new ColumnInfo("OrderId", "INT", false, true, true),
                new ColumnInfo("CustomerId", "INT", false, false, false),
                new ColumnInfo("OrderDate", "DATETIME2(7)", false, false, false),
                new ColumnInfo("Total", "MONEY", true, false, false, Insertable: false),
            }),
            new DbObject("dbo", "Customers", ObjectKind.Table, new[]
            {
                new ColumnInfo("CustomerId", "INT", false, true, true),
                new ColumnInfo("Name", "NVARCHAR(100)", false, false, false),
            }),
        },
        Array.Empty<ForeignKey>());

    private static ColumnPicker At(string sql, bool qualifyColumns = true, ICatalogSource? catalog = null) =>
        ColumnPicker.At(sql.Replace("|", ""), sql.IndexOf('|'), catalog ?? new Catalog(Sales), "Sales", qualifyColumns);

    /// <summary>Picks the named columns, each as "Qualifier.Column" or "Column" of the only table, in that order.</summary>
    private static string Write(ColumnPicker picker, params string[] picks) =>
        picker.Write(picks.Select(p =>
        {
            var dot = p.IndexOf('.');
            var table = dot < 0 ? picker.Tables.Single() : picker.Tables.Single(t => t.Qualifier == p.Substring(0, dot));
            return (table, table.Object.Columns.Single(c => c.Name == p.Substring(dot + 1)));
        }));

    private static string[] Offered(ColumnPicker picker) =>
        picker.Tables.SelectMany(t => t.Object.Columns.Select(c => t.Qualifier + "." + c.Name)).ToArray();

    [Fact]
    public void Writes_the_picks_in_pick_order_unqualified_for_a_lone_table_without_alias()
    {
        var picker = At("SELECT | FROM dbo.Orders");
        Assert.Equal(new[] { "Orders.OrderId", "Orders.CustomerId", "Orders.OrderDate", "Orders.Total" }, Offered(picker));
        Assert.Equal("OrderDate, OrderId", Write(picker, "OrderDate", "OrderId"));
    }

    [Fact]
    public void A_lone_aliased_table_is_qualified_only_when_aliases_are_wanted()
    {
        Assert.Equal("O.OrderId, O.OrderDate", Write(At("SELECT | FROM dbo.Orders AS O"), "OrderId", "OrderDate"));
        Assert.Equal("OrderId, OrderDate", Write(At("SELECT | FROM dbo.Orders AS O", qualifyColumns: false), "OrderId", "OrderDate"));
    }

    [Fact]
    public void Several_tables_are_always_qualified()
    {
        var picker = At("SELECT | FROM dbo.Orders O JOIN dbo.Customers C ON C.CustomerId = O.CustomerId", qualifyColumns: false);
        Assert.Equal(new[] { "O", "C" }, picker.Tables.Select(t => t.Qualifier));
        Assert.Equal("C.Name, O.OrderId", Write(picker, "C.Name", "O.OrderId"));
    }

    [Fact]
    public void A_long_list_goes_one_per_line_aligned_under_the_first()
    {
        Assert.Equal(
            "O.OrderId,\r\n" +
            "       O.CustomerId,\r\n" +
            "       O.OrderDate,\r\n" +
            "       O.Total",
            Write(At("SELECT |\r\nFROM dbo.Orders O"), "OrderId", "CustomerId", "OrderDate", "Total"));
        Assert.Equal("O.OrderId,\n\t       O.CustomerId,\n\t       O.OrderDate,\n\t       O.Total",
            Write(At("\tSELECT |\nFROM dbo.Orders O"), "OrderId", "CustomerId", "OrderDate", "Total"));
    }

    [Fact]
    public void Group_by_and_order_by_offer_the_query_tables()
    {
        Assert.Equal("O.CustomerId", Write(At("SELECT O.CustomerId, COUNT(*) FROM dbo.Orders O GROUP BY |"), "CustomerId"));
        Assert.Equal("O.OrderDate", Write(At("SELECT O.OrderId FROM dbo.Orders O ORDER BY |"), "OrderDate"));
    }

    [Fact]
    public void An_insert_column_list_offers_the_target_insertable_columns_never_qualified()
    {
        var picker = At("INSERT INTO dbo.Orders (OrderId, |)\nSELECT C.CustomerId FROM dbo.Customers C");
        Assert.True(picker.InsertList);
        Assert.Equal(new[] { "Orders.OrderId", "Orders.CustomerId", "Orders.OrderDate" }, Offered(picker));
        Assert.Equal("CustomerId, OrderDate", Write(picker, "CustomerId", "OrderDate"));

        Assert.True(At("INSERT dbo.Orders (|").InsertList);
    }

    [Fact]
    public void The_select_of_an_insert_offers_its_own_tables()
    {
        var picker = At("INSERT INTO dbo.Orders (CustomerId)\nSELECT | FROM dbo.Customers C");
        Assert.False(picker.InsertList);
        Assert.Equal("C.CustomerId", Write(picker, "CustomerId"));
    }

    [Fact]
    public void Script_tables_and_ctes_are_offered()
    {
        Assert.Equal(new[] { "P.Id", "P.Label" }, Offered(At("CREATE TABLE #Picked (Id INT, Label NVARCHAR(20));\nSELECT | FROM #Picked P")));
        Assert.Equal(new[] { "Recent.OrderId", "Recent.OrderDate" },
            Offered(At("WITH Recent AS (SELECT OrderId, OrderDate FROM dbo.Orders)\nSELECT | FROM Recent")));
    }

    [Fact]
    public void Loading_only_while_the_catalog_has_not_read_the_database()
    {
        var loading = At("SELECT | FROM dbo.Orders", catalog: new Catalog(null));
        Assert.True(loading.Loading);
        Assert.Empty(loading.Tables);

        Assert.False(At("SELECT | FROM dbo.Orders", catalog: EmptyCatalog.Instance).Loading); // no connection
        Assert.False(At("SELECT | FROM dbo.Missing").Loading);
        Assert.False(At("SELECT |").Loading);
    }
}
