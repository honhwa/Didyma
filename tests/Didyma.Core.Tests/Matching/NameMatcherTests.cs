using System.Linq;
using Didyma.Core.Matching;
using Xunit;

namespace Didyma.Core.Tests.Matching;

public class NameMatcherTests
{
    [Theory]
    [InlineData("WideWorldImportersSales", new[] { "Wide", "World", "Importers", "Sales" })]
    [InlineData("XYEcomStoreFront", new[] { "XY", "Ecom", "Store", "Front" })]
    [InlineData("user_role", new[] { "user", "role" })]
    [InlineData("Product2Size", new[] { "Product", "2", "Size" })]
    [InlineData("TBL_X", new[] { "TBL", "X" })]
    [InlineData("Ongoing Qty", new[] { "Ongoing", "Qty" })]
    public void Splits_names_into_words(string name, string[] words) => Assert.Equal(words, NameWords.Split(name));

    [Theory]
    [InlineData("WWIS", "WideWorldImportersSales")]
    [InlineData("wwis", "WideWorldImportersSales")]
    [InlineData("pv", "ProductVariant")]
    [InlineData("WidWor", "WideWorldImportersSales")]
    [InlineData("prsi", "product_size")]
    [InlineData("wwis", "wwecomimportsales")]
    [InlineData("Vari", "ProductVariant")]
    [InlineData("", "Anything")]
    public void Matches(string typed, string candidate) => Assert.True(NameMatcher.Score(typed, candidate) > 0);

    [Theory]
    [InlineData("xyz", "Product")]
    [InlineData("WWISX", "WideWorldImportersSales")]
    [InlineData("k", "Product")]
    public void Does_not_match(string typed, string candidate) => Assert.Equal(0, NameMatcher.Score(typed, candidate));

    [Theory]
    [InlineData("WWIS", "WideWorldImportersSales", "0:1 4:1 9:1 18:1")]
    [InlineData("Prod", "Product", "0:4")]
    [InlineData("WidWor", "WideWorldImportersSales", "0:3 4:3")]
    [InlineData("vari", "ProductVariant", "7:4")]
    [InlineData("wwis", "wwecomimportsales", "0:1 1:1 6:1 12:1")]
    [InlineData("xyz", "Product", "")]
    public void Highlights_the_matched_characters(string typed, string candidate, string expected) =>
        Assert.Equal(expected, string.Join(" ", NameMatcher.Highlights(typed, candidate).Select(s => $"{s.Start}:{s.Length}")));

    [Theory]
    [InlineData("User", "User", "UserRole")]                                  // exact beats prefix
    [InlineData("User", "UserRole", "AppUser")]                               // prefix beats substring
    [InlineData("WWIS", "WideWorldImportersSales", "WideWorldImportersSupply2")] // all initials beat initials prefix
    [InlineData("WWIS", "WideWorldImportersSupply2", "WWEcomImportersSales")]      // no skipped word beats a skipped word
    [InlineData("pv", "ProductVariant", "PreviewTable")]                  // initials beat letters in order
    [InlineData("Prod", "Product", "Products")]                               // shorter wins a tie
    public void Ranks(string typed, string better, string worse) =>
        Assert.True(NameMatcher.Score(typed, better) > NameMatcher.Score(typed, worse),
            $"{better}={NameMatcher.Score(typed, better)} {worse}={NameMatcher.Score(typed, worse)}");
}
