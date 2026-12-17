using System.Linq;
using Didyma.Core.Navigation;
using Xunit;

namespace Didyma.Core.Tests.Navigation;

public class OutlineTests
{
    [Theory]
    [InlineData("SELECT o.Id FROM dbo.Orders AS o JOIN dbo.Lines AS l ON l.OrderId = o.Id;", "SELECT … FROM dbo.Orders")]
    [InlineData("SELECT Id INTO #Work FROM dbo.Orders;", "SELECT INTO #Work")]
    [InlineData("INSERT INTO [Sales].[Order Lines] (Id) VALUES (1);", "INSERT [Sales].[Order Lines]")]
    [InlineData("UPDATE dbo.Orders SET Total = 0;", "UPDATE dbo.Orders")]
    [InlineData("DELETE FROM dbo.Orders WHERE Id = 1;", "DELETE dbo.Orders")]
    [InlineData("DECLARE @From DATE, @To DATE;", "DECLARE @From, @To")]
    [InlineData("EXEC dbo.Refresh @Days = 1;", "EXEC dbo.Refresh")]
    [InlineData("CREATE OR ALTER PROC dbo.Refresh AS SELECT 1;", "CREATE OR ALTER PROCEDURE dbo.Refresh")]
    [InlineData("DROP TABLE IF EXISTS #Work;", "DROP TABLE #Work")]
    [InlineData("CREATE NONCLUSTERED INDEX IX_Orders_Date ON dbo.Orders (OrderDate);", "CREATE INDEX IX_Orders_Date")]
    [InlineData("WITH Recent AS (SELECT 1 AS X) SELECT * FROM Recent;", "WITH Recent … SELECT … FROM Recent")]
    public void Statements_are_named_by_what_they_do(string text, string label) =>
        Assert.Equal(label, Outline.Build(text).Single().Label);

    [Fact]
    public void Regions_and_blocks_hold_what_is_inside_them()
    {
        var text = "--region Setup\nDECLARE @Days INT = 7;\n--endregion\nCREATE PROCEDURE dbo.Refresh AS\nBEGIN\n    --region Work\n    UPDATE dbo.Orders SET Total = 0;\n    --endregion\nEND";
        var items = Outline.Build(text);
        Assert.Equal(new[] { "Setup", "CREATE PROCEDURE dbo.Refresh" }, items.Select(i => i.Label));
        Assert.True(items[0].IsRegion);
        Assert.Equal("DECLARE @Days", items[0].Children.Single().Label);
        var work = Flatten(items[1]).Single(i => i.IsRegion);
        Assert.Equal("Work", work.Label);
        Assert.Equal("UPDATE dbo.Orders", work.Children.Single().Label);
        Assert.Equal(text.IndexOf("UPDATE"), work.Children.Single().Start);
    }

    private static System.Collections.Generic.IEnumerable<OutlineItem> Flatten(OutlineItem item) =>
        new[] { item }.Concat(item.Children.SelectMany(Flatten));
}
