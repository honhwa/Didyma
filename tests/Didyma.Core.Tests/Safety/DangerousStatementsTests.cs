using System.Linq;
using Didyma.Core.Safety;
using Xunit;

namespace Didyma.Core.Tests.Safety;

public class DangerousStatementsTests
{
    private static string[] Found(string sql) => DangerousStatements.Find(sql).Select(s => $"{s.Line}: {s.Description}").ToArray();

    [Theory]
    [InlineData("DELETE FROM dbo.Orders", "1: DELETE dbo.Orders without WHERE")]
    [InlineData("delete Sales.dbo.Orders", "1: DELETE Sales.dbo.Orders without WHERE")]
    [InlineData("DELETE TOP (10) PERCENT FROM [dbo].[Orders]", "1: DELETE [dbo].[Orders] without WHERE")]
    [InlineData("UPDATE dbo.Orders SET Status = 1", "1: UPDATE dbo.Orders without WHERE")]
    [InlineData("UPDATE O SET Status = 1 FROM dbo.Orders AS O JOIN dbo.Customers AS C ON C.Id = O.CustomerId", "1: UPDATE O without WHERE")]
    [InlineData("UPDATE dbo.Orders WITH (ROWLOCK) SET Status = CASE WHEN Total > 0 THEN 1 ELSE 2 END", "1: UPDATE dbo.Orders without WHERE")]
    [InlineData("DROP TABLE dbo.Orders", "1: DROP TABLE dbo.Orders")]
    [InlineData("DROP TABLE IF EXISTS dbo.Orders, dbo.Lines", "1: DROP TABLE dbo.Orders, dbo.Lines")]
    [InlineData("DROP DATABASE Sales", "1: DROP DATABASE Sales")]
    [InlineData("DROP PROCEDURE dbo.GetOrders", "1: DROP PROCEDURE dbo.GetOrders")]
    [InlineData("ALTER TABLE dbo.Orders DROP COLUMN Notes", "1: DROP COLUMN Notes")]
    [InlineData("TRUNCATE TABLE dbo.Orders", "1: TRUNCATE TABLE dbo.Orders")]
    public void Finds_dangerous_statements(string sql, string expected)
    {
        Assert.Equal(new[] { expected }, Found(sql));
    }

    [Theory]
    [InlineData("DELETE FROM dbo.Orders WHERE Id = 1")]
    [InlineData("UPDATE dbo.Orders SET Status = 1 WHERE Id = 1")]
    [InlineData("UPDATE O SET Status = 1 FROM dbo.Orders AS O JOIN dbo.Customers AS C ON C.Id = O.CustomerId WHERE C.Id = 7")]
    [InlineData("DELETE O FROM dbo.Orders O WHERE EXISTS (SELECT 1 FROM dbo.Lines L WHERE L.OrderId = O.Id)")]
    [InlineData("DELETE FROM dbo.Orders WHERE CURRENT OF OrderCursor")]
    [InlineData("SELECT * FROM dbo.Orders -- DELETE FROM dbo.Orders\n/* DROP TABLE dbo.Orders */")]
    [InlineData("SELECT 'DELETE FROM dbo.Orders', N'TRUNCATE TABLE dbo.Orders'")]
    [InlineData("DELETE FROM #Orders; UPDATE @Orders SET Status = 1; TRUNCATE TABLE #Orders; DROP TABLE IF EXISTS #Orders")]
    [InlineData("GRANT SELECT, UPDATE, DELETE ON dbo.Orders TO Clerk")]
    [InlineData("ALTER TABLE dbo.Lines ADD CONSTRAINT FK_Lines FOREIGN KEY (OrderId) REFERENCES dbo.Orders (Id) ON DELETE CASCADE ON UPDATE NO ACTION")]
    [InlineData("DECLARE c CURSOR FOR SELECT Id FROM dbo.Orders FOR UPDATE OF Status")]
    [InlineData("MERGE dbo.Orders AS T USING dbo.Staging AS S ON T.Id = S.Id WHEN MATCHED THEN UPDATE SET Status = S.Status WHEN NOT MATCHED BY SOURCE THEN DELETE;")]
    [InlineData("UPDATE STATISTICS dbo.Orders")]
    [InlineData("ALTER TABLE dbo.Orders DROP CONSTRAINT DF_Orders_Status")]
    [InlineData("SELECT D.Id FROM dbo.[Delete] AS D")]
    public void Ignores_safe_statements(string sql)
    {
        Assert.Empty(Found(sql));
    }

    [Fact]
    public void A_where_in_a_subquery_or_the_next_statement_does_not_count()
    {
        Assert.Equal(new[] { "1: DELETE dbo.Orders without WHERE" }, Found("DELETE FROM dbo.Orders OUTPUT deleted.Id INTO @Ids (Id)\nSELECT * FROM dbo.Lines WHERE Id = 1"));
        Assert.Equal(new[] { "1: UPDATE dbo.Orders without WHERE" }, Found("UPDATE dbo.Orders SET Total = (SELECT SUM(Amount) FROM dbo.Lines L WHERE L.OrderId = 1)"));
        Assert.Equal(new[] { "1: UPDATE dbo.Orders without WHERE" }, Found("UPDATE dbo.Orders SET Status = 1; SELECT 1 WHERE 1 = 1"));
        Assert.Equal(new[] { "1: UPDATE dbo.Orders without WHERE" }, Found("UPDATE dbo.Orders SET Status = 1\nSET @Count = 2 WHERE 1 = 1"));
        Assert.Equal(new[] { "2: DELETE dbo.Orders without WHERE" }, Found("IF @Purge = 1\n  DELETE FROM dbo.Orders\nELSE\n  DELETE FROM dbo.Orders WHERE Id = @Id"));
        Assert.Equal(new[] { "1: DELETE dbo.Orders without WHERE" }, Found("BEGIN DELETE FROM dbo.Orders END SELECT 1 WHERE 1 = 1"));
    }

    [Fact]
    public void Reports_lines_in_order()
    {
        Assert.Equal(
            new[] { "2: TRUNCATE TABLE dbo.Lines", "4: DELETE dbo.Orders without WHERE" },
            Found("SELECT 1\r\nTRUNCATE TABLE dbo.Lines\r\nGO\r\nDELETE FROM dbo.Orders"));
    }

    [Fact]
    public void Nowarn_on_the_line_silences_that_statement()
    {
        Assert.Equal(
            new[] { "2: DELETE dbo.Lines without WHERE" },
            Found("DELETE FROM dbo.Orders -- nowarn: nightly purge\nDELETE FROM dbo.Lines\n/* NoWarn */ DROP TABLE dbo.Staging"));
        Assert.Equal(new[] { "1: DELETE dbo.Orders without WHERE" }, Found("DELETE FROM dbo.Orders -- nowarning is not a word we know"));
    }

    [Fact]
    public void Nowarn_on_its_own_line_silences_until_endwarn()
    {
        const string sql = "-- nowarn\nDELETE FROM dbo.Orders\nDROP TABLE dbo.Lines\n-- endwarn\nTRUNCATE TABLE dbo.Staging\n--nowarn\nDROP TABLE dbo.Archive";
        Assert.Equal(new[] { "5: TRUNCATE TABLE dbo.Staging" }, Found(sql));
    }

    [Fact]
    public void Bodies_of_modules_being_created_are_skipped_until_go()
    {
        const string sql = "CREATE OR ALTER PROCEDURE dbo.Purge AS\nBEGIN\n  DELETE FROM dbo.Orders\n  DROP TABLE dbo.Staging\nEND\nGO\nDROP TABLE dbo.Staging";
        Assert.Equal(new[] { "7: DROP TABLE dbo.Staging" }, Found(sql));
        Assert.Empty(Found("CREATE TRIGGER dbo.OnDelete ON dbo.Orders AFTER DELETE AS\nIF UPDATE(Status) DELETE FROM dbo.Lines"));
    }

    [Fact]
    public void Unfinished_text_never_throws()
    {
        foreach (var sql in new[] { "", "DELETE", "DELETE FROM", "UPDATE", "DROP", "DROP TABLE", "TRUNCATE TABLE", "DELETE TOP (", "UPDATE t SET a = (", "/* nowarn", "-- nowarn" })
        {
            DangerousStatements.Find(sql);
        }

        Assert.Equal(new[] { "1: DELETE without WHERE" }, Found("DELETE FROM"));
    }
}
