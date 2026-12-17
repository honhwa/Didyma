using Didyma.Core.Navigation;
using Xunit;

namespace Didyma.Core.Tests.Navigation;

public class InsertPairsTests
{
    private const string Insert = "INSERT INTO dbo.Orders (Id, OrderDate, Total)\nVALUES (1, DATEADD(DAY, 1, GETDATE()), 9.5),\n       (2, NULL, 0);";

    [Theory]
    [InlineData("OrderDate", "DATEADD(")]
    [InlineData("Total)", "9.5")]
    [InlineData("DATEADD(DAY", "OrderDate")]
    [InlineData("GETDATE()", "OrderDate")]
    [InlineData("0);", "Total")]
    [InlineData("2, NULL", "Id")]
    public void Columns_and_values_point_at_each_other(string at, string partner)
    {
        var caret = Insert.IndexOf(at) + 1;
        Assert.Equal(Insert.IndexOf(partner), InsertPairs.PartnerOf(Insert, caret));
    }

    [Theory]
    [InlineData("INSERT INTO dbo.Orders VALUES (1, 2);", "2")]
    [InlineData("INSERT INTO dbo.Orders (Id) SELECT Id FROM dbo.Old;", "Id")]
    [InlineData("SELECT Id, Total FROM dbo.Orders;", "Total")]
    public void Nothing_without_both_lists(string text, string at) =>
        Assert.Null(InsertPairs.PartnerOf(text, text.IndexOf(at) + 1));
}
