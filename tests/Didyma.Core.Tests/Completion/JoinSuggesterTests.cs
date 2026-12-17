using System.Linq;
using Didyma.Core.Catalog;
using Didyma.Core.Completion;
using Xunit;

namespace Didyma.Core.Tests.Completion;

public class JoinSuggesterTests
{
    internal static ColumnInfo Col(string name, bool pk = false) => new(name, "INT", !pk, pk, pk);

    internal static DatabaseCatalog Shop(string name = "Shop") => new(name,
        new[]
        {
            new DbObject("dbo", "Product", ObjectKind.Table, new[] { Col("ProductId", true), Col("Name") }),
            new DbObject("dbo", "ProductVariant", ObjectKind.Table, new[] { Col("ProductVariantId", true), Col("ProductId"), Col("ColorId"), Col("CreatedUserId") }),
            new DbObject("dbo", "Color", ObjectKind.Table, new[] { Col("ColorId", true), Col("Name") }),
            new DbObject("dbo", "User", ObjectKind.Table, new[] { Col("UserId", true), Col("UserName") }),
            new DbObject("dbo", "OrderLine", ObjectKind.Table, new[] { Col("OrderLineId", true), Col("ProductVariantId") }),
            new DbObject("dbo", "GetProduct", ObjectKind.Procedure, new ColumnInfo[0]),
        },
        new[] { new ForeignKey("dbo", "ProductVariant", "dbo", "Product", new[] { new KeyColumnPair("ProductId", "ProductId") }) });

    private static ResolvedTable Variant(DatabaseCatalog db) => new("PV", db.Find(null, "ProductVariant")!, db, null);

    [Fact]
    public void Suggests_foreign_keys_first_then_naming_both_ways()
    {
        var db = Shop();
        var suggestions = JoinSuggester.Suggest(new[] { Variant(db) }, new[] { "PV" });

        Assert.Equal(
            new[]
            {
                ("Product", "P", "P.ProductId = PV.ProductId", JoinSource.ForeignKey),
                ("Color", "C", "C.ColorId = PV.ColorId", JoinSource.Naming),
                ("User", "U", "U.UserId = PV.CreatedUserId", JoinSource.Naming),
                ("OrderLine", "OL", "OL.ProductVariantId = PV.ProductVariantId", JoinSource.Naming),
            },
            suggestions.Select(s => (s.Target.Name, s.Alias, s.Condition, s.Source)).ToArray());
    }

    [Fact]
    public void Skips_tables_already_in_scope()
    {
        var db = Shop();
        var product = new ResolvedTable("P", db.Find(null, "Product")!, db, null);
        var suggestions = JoinSuggester.Suggest(new[] { Variant(db), product }, new[] { "PV", "P" });
        Assert.DoesNotContain(suggestions, s => s.Target.Name is "Product" or "ProductVariant");
    }

    [Fact]
    public void Joins_composite_keys_with_and_and_avoids_used_aliases()
    {
        var db = new DatabaseCatalog("Db",
            new[]
            {
                new DbObject("dbo", "OrderHeader", ObjectKind.Table, new[] { Col("CompanyId", true), Col("OrderNo", true) }),
                new DbObject("dbo", "OrderDetail", ObjectKind.Table, new[] { Col("CompanyId"), Col("OrderNo"), Col("LineNo") }),
            },
            new[] { new ForeignKey("dbo", "OrderDetail", "dbo", "OrderHeader", new[] { new KeyColumnPair("CompanyId", "CompanyId"), new KeyColumnPair("OrderNo", "OrderNo") }) });
        var scope = new[] { new ResolvedTable("OD", db.Find(null, "OrderDetail")!, db, null) };

        var join = Assert.Single(JoinSuggester.Suggest(scope, new[] { "OD", "OH" }), s => s.Source == JoinSource.ForeignKey);

        Assert.Equal("OH2", join.Alias);
        Assert.Equal("OH2.CompanyId = OD.CompanyId AND OH2.OrderNo = OD.OrderNo", join.Condition);
    }
}
