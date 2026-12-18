using System.Linq;
using Didyma.Core.Navigation;
using Xunit;

namespace Didyma.Core.Tests.Navigation;

public class StatementSplitterTests
{
    /// <summary>The text of each top-level statement.</summary>
    private static string[] Top(string sql) =>
        StatementSplitter.Split(sql).Select(s => sql.Substring(s.Start, s.End - s.Start)).ToArray();

    /// <summary>Every statement, nested ones after the one holding them, each as its first line.</summary>
    private static string[] All(string sql) =>
        StatementSplitter.Flatten(StatementSplitter.Split(sql))
            .Select(s => sql.Substring(s.Start, s.End - s.Start).Split('\n')[0].Trim())
            .ToArray();

    [Fact]
    public void Statements_end_at_a_semicolon_or_where_the_next_one_starts()
    {
        Assert.Equal(new[] { "SELECT 1", "SELECT 2;", "SELECT * FROM dbo.Orders WHERE Id = 3" },
            Top("SELECT 1\nSELECT 2;\nSELECT * FROM dbo.Orders WHERE Id = 3"));
        Assert.Equal(new[] { "SELECT 1;", "SELECT 2" }, Top("SELECT 1;SELECT 2"));
    }

    [Fact]
    public void Dml_keeps_its_select_set_and_values()
    {
        Assert.Equal(
            new[] { "INSERT INTO dbo.Orders (Id) SELECT Id FROM dbo.Cart", "UPDATE dbo.Orders SET Total = 1 WHERE Id = 2",
                    "INSERT INTO dbo.Orders VALUES (1)", "SELECT 2", "DELETE FROM dbo.Orders" },
            Top("INSERT INTO dbo.Orders (Id) SELECT Id FROM dbo.Cart\nUPDATE dbo.Orders SET Total = 1 WHERE Id = 2\n" +
                "INSERT INTO dbo.Orders VALUES (1) SELECT 2\nDELETE FROM dbo.Orders"));
    }

    [Fact]
    public void A_cte_belongs_to_the_statement_after_it()
    {
        Assert.Equal(new[] { "WITH c (a) AS (SELECT 1) INSERT INTO dbo.T SELECT a FROM c", "SELECT 2" },
            Top(";WITH c (a) AS (SELECT 1) INSERT INTO dbo.T SELECT a FROM c\nSELECT 2"));
    }

    [Fact]
    public void Set_operations_cases_and_offset_fetch_stay_in_one_query()
    {
        Assert.Equal(
            new[] { "SELECT 1 UNION ALL SELECT 2 EXCEPT SELECT 3", "SELECT CASE WHEN a = 1 THEN 'x' ELSE 'y' END FROM dbo.T",
                    "SELECT a FROM dbo.T ORDER BY a OFFSET 10 ROWS FETCH NEXT 5 ROWS ONLY", "SELECT 4" },
            Top("SELECT 1 UNION ALL SELECT 2 EXCEPT SELECT 3\nSELECT CASE WHEN a = 1 THEN 'x' ELSE 'y' END FROM dbo.T\n" +
                "SELECT a FROM dbo.T ORDER BY a OFFSET 10 ROWS FETCH NEXT 5 ROWS ONLY\nSELECT 4"));
    }

    [Fact]
    public void If_else_holds_its_bodies()
    {
        const string sql = "IF @x = 1\n    SELECT 1\nELSE\n    SELECT 2\nPRINT 'done'";
        Assert.Equal(new[] { "IF @x = 1\n    SELECT 1\nELSE\n    SELECT 2", "PRINT 'done'" }, Top(sql));
        Assert.Equal(new[] { "IF @x = 1", "SELECT 1", "SELECT 2", "PRINT 'done'" }, All(sql));
    }

    [Fact]
    public void Blocks_nest_inside_if_and_while()
    {
        const string sql = "IF EXISTS (SELECT 1 FROM dbo.T)\nBEGIN\n    UPDATE dbo.T SET a = 1\n    DELETE FROM dbo.T\nEND\n" +
                           "WHILE @i < 3\nBEGIN\n    SET @i += 1\nEND\nSELECT 9";
        Assert.Equal(3, Top(sql).Length);
        Assert.Equal(new[] { "IF EXISTS (SELECT 1 FROM dbo.T)", "BEGIN", "UPDATE dbo.T SET a = 1", "DELETE FROM dbo.T",
                             "WHILE @i < 3", "BEGIN", "SET @i += 1", "SELECT 9" }, All(sql));
    }

    [Fact]
    public void Try_and_catch_are_one_statement()
    {
        const string sql = "BEGIN TRY\n    SELECT 1/0;\nEND TRY\nBEGIN CATCH\n    SELECT ERROR_MESSAGE();\nEND CATCH\nSELECT 2";
        Assert.Equal(new[] { sql.Substring(0, sql.IndexOf("\nSELECT 2")), "SELECT 2" }, Top(sql));
        Assert.Equal(new[] { "BEGIN TRY", "SELECT 1/0;", "SELECT ERROR_MESSAGE();", "SELECT 2" }, All(sql));
    }

    [Fact]
    public void Begin_tran_is_a_statement_not_a_block()
    {
        Assert.Equal(new[] { "BEGIN TRAN", "UPDATE dbo.T SET a = 1", "COMMIT" }, Top("BEGIN TRAN\nUPDATE dbo.T SET a = 1\nCOMMIT"));
    }

    [Fact]
    public void A_procedure_holds_its_body_up_to_go()
    {
        const string sql = "CREATE PROCEDURE dbo.p @a INT, @b AS VARCHAR(10) AS\nSET NOCOUNT ON\nSELECT @a\nGO\nEXEC dbo.p 1, 'x'";
        Assert.Equal(new[] { "CREATE PROCEDURE dbo.p @a INT, @b AS VARCHAR(10) AS", "SET NOCOUNT ON", "SELECT @a", "EXEC dbo.p 1, 'x'" }, All(sql));
        Assert.Equal(2, Top(sql).Length);
    }

    [Fact]
    public void A_trigger_header_and_update_check_are_not_statements()
    {
        const string sql = "CREATE OR ALTER TRIGGER tr ON dbo.T AFTER INSERT, UPDATE AS\nIF UPDATE(a)\n    PRINT 'a'";
        Assert.Equal(new[] { "CREATE OR ALTER TRIGGER tr ON dbo.T AFTER INSERT, UPDATE AS", "IF UPDATE(a)", "PRINT 'a'" }, All(sql));
    }

    [Fact]
    public void An_inline_function_and_a_view_are_one_statement()
    {
        Assert.Single(Top("CREATE FUNCTION dbo.f() RETURNS TABLE AS RETURN SELECT 1 AS a"));
        Assert.Single(Top("CREATE OR ALTER VIEW dbo.v AS WITH c AS (SELECT 1 AS a) SELECT a FROM c UNION SELECT 2"));
    }

    [Fact]
    public void Ddl_and_permission_clauses_stay_in_their_statement()
    {
        Assert.Equal(
            new[]
            {
                "DROP TABLE IF EXISTS #t", "CREATE TABLE #t (a INT)",
                "ALTER TABLE dbo.T ADD CONSTRAINT fk FOREIGN KEY (a) REFERENCES dbo.U (a) ON DELETE SET NULL ON UPDATE CASCADE",
                "ALTER TABLE dbo.T ALTER COLUMN b INT", "GRANT SELECT, INSERT ON dbo.T TO Reader",
                "SET IDENTITY_INSERT dbo.T ON", "INSERT INTO dbo.T (a) VALUES (1)",
                "DECLARE c CURSOR FOR SELECT a FROM dbo.T FOR UPDATE", "OPEN c",
            },
            Top("DROP TABLE IF EXISTS #t\nCREATE TABLE #t (a INT)\n" +
                "ALTER TABLE dbo.T ADD CONSTRAINT fk FOREIGN KEY (a) REFERENCES dbo.U (a) ON DELETE SET NULL ON UPDATE CASCADE\n" +
                "ALTER TABLE dbo.T ALTER COLUMN b INT\nGRANT SELECT, INSERT ON dbo.T TO Reader\n" +
                "SET IDENTITY_INSERT dbo.T ON\nINSERT INTO dbo.T (a) VALUES (1)\n" +
                "DECLARE c CURSOR FOR SELECT a FROM dbo.T FOR UPDATE\nOPEN c"));
    }

    [Fact]
    public void Merge_runs_to_its_semicolon()
    {
        Assert.Equal(2, Top("MERGE INTO dbo.T AS x USING dbo.S AS y ON x.a = y.a\nWHEN MATCHED THEN UPDATE SET x.b = y.b\n" +
                            "WHEN NOT MATCHED THEN INSERT (a) VALUES (y.a)\nOUTPUT $action;\nSELECT 1").Length);
    }

    private static string? AtCaret(string sql)
    {
        var caret = sql.IndexOf('|');
        var text = sql.Remove(caret, 1);
        var s = StatementSplitter.At(text, caret);
        return s is null ? null : text.Substring(s.Start, s.End - s.Start);
    }

    [Theory]
    [InlineData("SELECT 1;\nSELECT 2 FROM dbo.T WH|ERE a = 1;", "SELECT 2 FROM dbo.T WHERE a = 1;")]
    [InlineData("SELECT 1;   |\nSELECT 2", "SELECT 1;")]
    [InlineData("IF @x =| 1\nBEGIN\n    SELECT 1\nEND", "IF @x = 1\nBEGIN\n    SELECT 1\nEND")]
    [InlineData("IF @x = 1\nBEGIN\n    SEL|ECT 1\nEND", "SELECT 1")]
    [InlineData("SELECT 1\n|\nSELECT 2", null)]
    public void At_finds_the_innermost_statement_or_the_one_ending_on_the_line(string sql, string? expected)
    {
        Assert.Equal(expected, AtCaret(sql));
    }

    [Fact]
    public void Next_and_previous_walk_the_statement_starts()
    {
        const string sql = "SELECT 1;\nIF @x = 1\n    SELECT 2\nSELECT 3";
        var second = sql.IndexOf("IF");
        Assert.Equal(second, StatementSplitter.Next(sql, 3));
        Assert.Equal(sql.IndexOf("SELECT 2"), StatementSplitter.Next(sql, second));
        Assert.Equal(second, StatementSplitter.Previous(sql, second + 4));
        Assert.Equal(0, StatementSplitter.Previous(sql, second));
        Assert.Null(StatementSplitter.Next(sql, sql.Length));
        Assert.Null(StatementSplitter.Previous(sql, 0));
    }

    [Fact]
    public void Find_spans_the_statements_in_the_text_whatever_its_line_endings()
    {
        const string text = "SELECT 1;\r\nSELECT * FROM ops.FlightLeg;\r\nSELECT * FROM fleet.Aircraft\r\nGO\r\nSELECT 2";
        var span = StatementSplitter.Find(text, "-- legs and aircraft\nSELECT * FROM ops.FlightLeg;\nSELECT * FROM fleet.Aircraft\n");

        Assert.NotNull(span);
        Assert.Equal("SELECT * FROM ops.FlightLeg;\r\nSELECT * FROM fleet.Aircraft", text.Substring(span!.Value.Start, span.Value.End - span.Value.Start));
    }

    [Theory]
    [InlineData("SELECT 1;\nSELECT * FROM ops.FlightLeg;\nSELECT * FROM ops.FlightLeg;", "SELECT * FROM ops.FlightLeg;", 10)]
    [InlineData("IF @x = 1\nBEGIN\n    SELECT * FROM ops.FlightLeg\nEND", "SELECT * FROM ops.FlightLeg", 20)]
    [InlineData("SELECT 1;\nSELECT * FROM ops.FlightLeg;\nSELECT 2", "SELECT * FROM ops.FlightLeg;\r\nSELECT 2", 10)]
    public void Find_takes_the_first_place_nested_ones_included(string text, string sql, int start)
    {
        var span = StatementSplitter.Find(text, sql);

        Assert.Equal(start, span?.Start);
        Assert.Equal(sql.Replace("\r\n", "\n"), text.Substring(span!.Value.Start, span.Value.End - span.Value.Start));
    }

    [Theory]
    [InlineData("SELECT FlightLegId FROM ops.FlightLeg")]
    [InlineData("SELECT * FROM ops.FlightLeg WHERE Origin = 'IST'")]
    [InlineData("-- SELECT * FROM ops.FlightLeg")]
    [InlineData("SELECT 'SELECT * FROM ops.FlightLeg' AS Note")]
    [InlineData("")]
    public void Find_is_null_when_the_text_does_not_hold_the_whole_statement(string text) =>
        Assert.Null(StatementSplitter.Find(text, "SELECT * FROM ops.FlightLeg"));
}
