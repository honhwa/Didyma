using System.Linq;
using Didyma.Core.Completion;
using Didyma.Core.Expansion;
using Didyma.Core.Matching;
using Didyma.Core.Parsing;
using Xunit;

namespace Didyma.Core.Tests.Completion;

public class ScriptObjectTests
{
    private static CompletionList Complete(string sql)
    {
        var caret = sql.IndexOf('|');
        return CompletionEngine.Complete(sql.Remove(caret, 1), caret, EmptyCatalog.Instance, null);
    }

    private static CompletionCandidate Best(CompletionList list) => list.Items
        .Where(i => NameMatcher.Score(list.Context.Prefix, i.FilterText) > 0)
        .OrderByDescending(i => NameMatcher.Score(list.Context.Prefix, i.FilterText))
        .ThenBy(i => i.Priority).First();

    private static string[] Columns(CompletionList list) =>
        list.Items.Where(i => i.Kind == CandidateKind.Column).Select(i => i.InsertText).ToArray();

    [Fact]
    public void A_temp_table_created_above_is_offered_with_its_columns()
    {
        const string script = "CREATE TABLE #Orders (OrderId INT IDENTITY PRIMARY KEY, Total DECIMAL(18, 2) NOT NULL, Note NVARCHAR(MAX));\nGO\n";
        var table = Best(Complete(script + "select * from #Or|"));
        Assert.Equal(("#Orders AS O", "temp table"), (table.InsertText, table.Detail));
        Assert.Equal(new[] { "OrderId", "Total", "Note" }, table.Object!.Columns.Select(c => c.Name));
        Assert.Equal(new[] { "INT", "DECIMAL(18, 2)", "NVARCHAR(MAX)" }, table.Object.Columns.Select(c => c.Type));

        Assert.Equal(new[] { "O.OrderId", "O.Total", "O.Note" }, Columns(Complete(script + "select * from #Orders AS O where |")));
    }

    [Fact]
    public void Select_into_takes_the_columns_of_its_select_list()
    {
        const string script = "CREATE TABLE #Orders (OrderId INT, Total MONEY, CustomerId INT);\n" +
                              "SELECT o.OrderId, o.Total AS Amount, Taxed = o.Total * 1.2, COUNT(*) AS Lines INTO #Summary FROM #Orders AS o;\n";
        Assert.Equal(new[] { "S.OrderId", "S.Amount", "S.Taxed", "S.Lines" }, Columns(Complete(script + "select * from #Summary AS S where |")));
    }

    [Fact]
    public void Table_variables_ctes_and_their_columns()
    {
        Assert.Equal(new[] { "T.Id", "T.Code" }, Columns(Complete("DECLARE @Codes TABLE (Id INT, Code VARCHAR(10));\nselect * from @Codes AS T where |")));
        Assert.Equal("@Codes AS C", Best(Complete("DECLARE @Codes TABLE (Id INT, Code VARCHAR(10));\nselect * from @C|")).InsertText);
        Assert.Equal(new[] { "R.OrderId", "R.Total" },
            Columns(Complete("CREATE TABLE #Orders (OrderId INT, Total MONEY);\nWITH Recent AS (SELECT OrderId, Total FROM #Orders)\nSELECT * FROM Recent AS R WHERE |")));
        Assert.Equal(new[] { "X.A", "X.B" },
            Columns(Complete("WITH Pairs (A, B) AS (SELECT 1, 2)\nSELECT * FROM Pairs AS X WHERE |")));
    }

    [Fact]
    public void Star_expands_to_the_columns_of_a_temp_table()
    {
        const string sql = "CREATE TABLE #Orders (OrderId INT, Total MONEY);\nSELECT * FROM #Orders";
        var edit = TabExpander.TryExpand(sql, sql.IndexOf('*') + 1, EmptyCatalog.Instance, null);
        Assert.NotNull(edit);
        Assert.Contains("OrderId", edit!.NewText);
        Assert.Contains("Total", edit.NewText);
    }

    [Fact]
    public void Variables_and_parameters_declared_above_are_offered()
    {
        const string script = "CREATE PROCEDURE dbo.Report @From DATE, @Top INT = 10, @Rows INT OUTPUT AS\nDECLARE @Total MONEY = 0, @Name NVARCHAR(50);\n";
        var list = Complete(script + "SELECT @|");
        Assert.Equal(ClauseKind.Variable, list.Context.Clause);
        var variables = list.Items.Where(i => i.Detail != "global").Select(i => (i.InsertText, i.Detail)).ToArray();
        Assert.Equal(new (string, string?)[] { ("@From", "DATE"), ("@Top", "INT"), ("@Rows", "INT"), ("@Total", "MONEY"), ("@Name", "NVARCHAR(50)") }, variables);
        Assert.Equal("@Total", Best(Complete(script + "SELECT @tot|")).InsertText);
        Assert.Equal("@@ROWCOUNT", Best(Complete(script + "SELECT @@ro|")).InsertText);
        Assert.DoesNotContain(Complete(script + "SELECT @@|").Items, i => i.InsertText == "@Total");
    }

    [Theory]
    [InlineData("DECLARE @a INT;\nDECLARE @|")]
    [InlineData("DECLARE @a INT, @|")]
    [InlineData("CREATE PROCEDURE dbo.P @a INT, @|")]
    public void No_list_where_a_new_variable_is_named(string sql) =>
        Assert.Equal(ClauseKind.None, Complete(sql).Context.Clause);

    [Fact]
    public void Variables_of_another_batch_are_not_offered()
    {
        var list = Complete("DECLARE @Old INT;\nGO\nDECLARE @New INT;\nSELECT @|");
        Assert.Contains(list.Items, i => i.InsertText == "@New");
        Assert.DoesNotContain(list.Items, i => i.InsertText == "@Old");
    }
}
