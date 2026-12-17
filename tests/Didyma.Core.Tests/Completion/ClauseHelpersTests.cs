using System.Linq;
using Didyma.Core.Completion;
using Didyma.Core.Expansion;
using Didyma.Core.Parsing;
using Xunit;

namespace Didyma.Core.Tests.Completion;

public class ClauseHelpersTests
{
    private static CompletionList Complete(string sql)
    {
        var caret = sql.IndexOf('|');
        return CompletionEngine.Complete(sql.Remove(caret, 1), caret, EmptyCatalog.Instance, null);
    }

    [Theory]
    [InlineData("select * from dbo.T option (|")]
    [InlineData("select * from dbo.T OPTION (RECOMPILE, MAX|")]
    public void Option_lists_query_hints(string sql)
    {
        var list = Complete(sql);
        Assert.Equal(ClauseKind.QueryHint, list.Context.Clause);
        Assert.Contains(list.Items, i => i.InsertText == "RECOMPILE");
        Assert.Contains(list.Items, i => i.InsertText == "MAXDOP " && i.DisplayText == "MAXDOP");
    }

    [Fact]
    public void Group_by_offers_every_expression_that_is_not_an_aggregate()
    {
        var list = Complete("SELECT o.CustomerId, YEAR(o.OrderDate) AS OrderYear, Region = c.Region, COUNT(*) AS Orders, SUM(o.Total) Total, 1 AS One,\n" +
                            "       ROW_NUMBER() OVER (ORDER BY o.CustomerId) AS N\nFROM dbo.Orders AS o JOIN dbo.Customers AS c ON c.Id = o.CustomerId\nGROUP BY |");
        var item = Assert.Single(list.Items, i => i.DisplayText == "All non-aggregated columns");
        Assert.Equal("o.CustomerId, YEAR(o.OrderDate), c.Region", item.InsertText);
        Assert.DoesNotContain(Complete("SELECT * FROM dbo.Orders WHERE |").Items, i => i.DisplayText == "All non-aggregated columns");
    }

    [Fact]
    public void Tab_writes_an_update_that_changes_nothing_until_edited()
    {
        const string script = "CREATE TABLE #Orders (OrderId INT PRIMARY KEY, Total MONEY, Note NVARCHAR(50), Stamp AS (Total * 2));\n";
        const string sql = script + "UPDATE #Orders";
        var edit = TabExpander.TryExpand(sql, sql.Length, EmptyCatalog.Instance, null);
        Assert.NotNull(edit);
        var result = sql.Remove(edit!.Start, edit.Length).Insert(edit.Start, edit.NewText);
        Assert.Equal(script + "UPDATE #Orders\nSET Total = Total,\n    Note  = Note\nWHERE OrderId = ", result);
        Assert.Equal(result.Length, edit.SelectionStart);
        Assert.Null(TabExpander.TryExpand(sql + " SET Total = 1", sql.Length, EmptyCatalog.Instance, null));
    }

    [Theory]
    [InlineData("INSERT INTO dbo.Orders (OrderId, Total, Note) VALUES (1, |", new[] { "OrderId", "Total", "Note" }, 1)]
    [InlineData("INSERT dbo.Orders (OrderId, Total) VALUES (1, 2), (3, |", new[] { "OrderId", "Total" }, 1)]
    [InlineData("INSERT INTO dbo.Orders VALUES (1, 2, |", null, 2)]
    public void A_value_knows_its_column(string sql, string[]? columns, int argument)
    {
        var values = Complete(sql).Context.Values;
        Assert.NotNull(values);
        Assert.Equal("Orders", values.Target.Name);
        Assert.Equal(columns, values.Columns);
        Assert.Equal(argument, values.Argument);
        Assert.Null(Complete("INSERT INTO dbo.Orders (OrderId, |").Context.Values);
    }
}
