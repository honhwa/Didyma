using System.Linq;
using Didyma.Core.Refactoring;
using Xunit;

namespace Didyma.Core.Tests.Refactoring;

public class RenamerTests
{
    /// <summary>The script with every rewritten place replaced by "X", for the caret at "|"; null when nothing is renameable.</summary>
    private static string? Renamed(string sql)
    {
        var caret = sql.IndexOf('|');
        var text = sql.Remove(caret, 1);
        var target = Renamer.At(text, caret);
        if (target is null) return null;
        foreach (var span in target.Spans.OrderByDescending(s => s.Start)) text = text.Remove(span.Start, span.Length).Insert(span.Start, "X");
        return text;
    }

    [Fact]
    public void An_alias_is_renamed_where_defined_and_used()
    {
        Assert.Equal(
            "SELECT X.Id, X.* FROM Sales.Orders AS X JOIN Sales.Lines L ON L.OrderId = X.Id WHERE X.Id > 1",
            Renamed("SELECT O.Id, |O.* FROM Sales.Orders AS O JOIN Sales.Lines L ON L.OrderId = O.Id WHERE O.Id > 1"));
    }

    [Fact]
    public void Each_union_branch_has_its_own_alias()
    {
        Assert.Equal(
            "SELECT X.Id FROM dbo.Orders X UNION ALL SELECT O.Id FROM dbo.OldOrders O",
            Renamed("SELECT O.Id FROM dbo.Orders |O UNION ALL SELECT O.Id FROM dbo.OldOrders O"));
    }

    [Fact]
    public void A_subquery_reaches_the_outer_alias_unless_it_defines_its_own()
    {
        Assert.Equal(
            "SELECT X.Id FROM dbo.Orders X WHERE EXISTS (SELECT 1 FROM dbo.Lines O WHERE O.Id = 1) " +
            "AND EXISTS (SELECT 1 FROM dbo.Lines L WHERE L.OrderId = X.Id)",
            Renamed("SELECT |O.Id FROM dbo.Orders O WHERE EXISTS (SELECT 1 FROM dbo.Lines O WHERE O.Id = 1) " +
                    "AND EXISTS (SELECT 1 FROM dbo.Lines L WHERE L.OrderId = O.Id)"));
    }

    [Fact]
    public void A_schema_with_the_alias_name_is_left_alone()
    {
        Assert.Equal("SELECT X.Name FROM S.Stores AS X", Renamed("SELECT S|.Name FROM S.Stores AS S"));
    }

    [Fact]
    public void Derived_tables_and_update_targets_are_aliases_too()
    {
        Assert.Equal("SELECT X.Total FROM (SELECT SUM(Total) AS Total FROM dbo.Orders) AS X",
            Renamed("SELECT D.Total FROM (SELECT SUM(Total) AS Total FROM dbo.Orders) AS D|"));
        Assert.Equal("UPDATE X SET X.Status = 1 FROM dbo.Orders AS X JOIN dbo.Lines L ON L.OrderId = X.Id",
            Renamed("UPDATE O| SET O.Status = 1 FROM dbo.Orders AS O JOIN dbo.Lines L ON L.OrderId = O.Id"));
    }

    [Fact]
    public void Another_statement_keeps_its_alias()
    {
        Assert.Equal("SELECT X.Id FROM dbo.Orders X;\nSELECT O.Id FROM dbo.Returns O",
            Renamed("SELECT O|.Id FROM dbo.Orders O;\nSELECT O.Id FROM dbo.Returns O"));
    }

    [Fact]
    public void A_variable_is_renamed_throughout_its_batch_only()
    {
        Assert.Equal("DECLARE X INT = 1; SELECT * FROM dbo.Orders WHERE Id = X\nGO\nSELECT @Id",
            Renamed("DECLARE @Id| INT = 1; SELECT * FROM dbo.Orders WHERE Id = @id\nGO\nSELECT @Id"));
    }

    [Theory]
    [InlineData("SELECT O.Id FROM dbo.Ord|ers O")]          // a table name
    [InlineData("SELECT Total AS Su|m FROM dbo.Orders")]    // a column alias
    [InlineData("SELECT @@ROW|COUNT")]                      // a system function
    [InlineData("SEL|ECT 1")]                               // a keyword
    public void Other_names_are_not_renamed(string sql)
    {
        Assert.Null(Renamed(sql));
    }
}
