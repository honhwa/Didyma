using System;
using System.Linq;
using Didyma.Core.Catalog;
using Xunit;

namespace Didyma.Core.Tests.Catalog;

public class CatalogModelTests
{
    private static IndexInfo Index(string type, bool unique, bool primaryKey, string keys, string included = "", string? filter = null) =>
        new("IX", type, unique, primaryKey,
            keys.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(k => k.Trim()).Select(k => new IndexColumn(k.TrimEnd('-'), k.EndsWith("-", StringComparison.Ordinal))).ToList(),
            included.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(c => c.Trim()).ToList(), filter);

    [Fact]
    public void Index_definitions_read_like_their_create_statement()
    {
        Assert.Equal("CLUSTERED PRIMARY KEY (OrderId)", Index("CLUSTERED", true, true, "OrderId").Definition);
        Assert.Equal("NONCLUSTERED (CustomerId, OrderDate DESC) INCLUDE (Total, Status)",
            Index("NONCLUSTERED", false, false, "CustomerId, OrderDate-", "Total, Status").Definition);
        Assert.Equal("UNIQUE NONCLUSTERED (Email) WHERE ([Email] IS NOT NULL)",
            Index("NONCLUSTERED", true, false, "Email", filter: "([Email] IS NOT NULL)").Definition);
        Assert.Equal("NONCLUSTERED COLUMNSTORE (Quantity, Price)", Index("NONCLUSTERED COLUMNSTORE", false, false, "", "Quantity, Price").Definition);
        Assert.Equal("CLUSTERED COLUMNSTORE", Index("CLUSTERED COLUMNSTORE", false, false, "", "OrderId, Quantity, Price").Definition);
    }

    [Theory]
    [InlineData("Confidential", "Contact Info", 20, "Confidential · Contact Info · rank Medium", false)]
    [InlineData("Highly Confidential", null, 30, "Highly Confidential · rank High", true)]
    [InlineData(null, "Financial", 40, "Financial · rank Critical", true)]
    [InlineData("Public", null, null, "Public", false)]
    [InlineData(null, null, 0, "rank None", false)]
    public void Classifications_sum_up_what_they_have(string? label, string? informationType, int? rank, string summary, bool high)
    {
        var classification = new Classification(label, informationType, rank);
        Assert.Equal(summary, classification.Summary);
        Assert.Equal(high, classification.IsHigh);
    }

    [Fact]
    public void Descriptions_are_trimmed_and_capped_at_a_word()
    {
        Assert.Null(CatalogText.Description(null));
        Assert.Null(CatalogText.Description("  \r\n "));
        Assert.Equal("Orders placed online.", CatalogText.Description("  Orders placed online.\r\n"));

        var cut = CatalogText.Description("Every order placed through the web shop, one row per order", 30)!;
        Assert.Equal("Every order placed through…", cut);

        var unbroken = CatalogText.Description(new string('x', 40), 30)!;
        Assert.Equal(30, unbroken.Length);
        Assert.EndsWith("…", unbroken);

        Assert.True(CatalogText.Description(string.Join(" ", Enumerable.Repeat("word", 400)))!.Length <= CatalogText.MaxDescription);
    }
}
