using System.Linq;
using Didyma.Core.Completion;
using Didyma.Core.Matching;
using Didyma.Core.Parsing;
using Xunit;

namespace Didyma.Core.Tests.Completion;

public class FunctionCompletionTests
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

    /// <summary>What committing the item writes, with | where the caret ends up.</summary>
    private static string Written(CompletionCandidate item)
    {
        if (item.Snippet is null) return item.InsertText + "|";
        var (text, cursor) = item.Snippet.Render("", "\n");
        return text.Insert(cursor, "|");
    }

    [Theory]
    [InlineData("select GETD|", "GETDATE()|")]
    [InlineData("select * from dbo.T where d < DATEA|", "DATEADD(|)")]
    [InlineData("select ISNU|", "ISNULL(|)")]
    [InlineData("select ROW_N|", "ROW_NUMBER() OVER (ORDER BY |)")]
    [InlineData("select NTIL|", "NTILE(|) OVER (ORDER BY )")]
    [InlineData("select CURRENT_T|", "CURRENT_TIMESTAMP|")]
    [InlineData("select COUN|", "COUNT(|)")]
    [InlineData("select GETD|()", "GETDATE|")]
    public void Functions_come_with_their_parentheses(string sql, string written) =>
        Assert.Equal(written, Written(Best(Complete(sql))));

    [Fact]
    public void A_function_shows_its_signature_and_what_it_does()
    {
        var item = Best(Complete("select DATEA|"));
        Assert.Equal(CandidateKind.BuiltInFunction, item.Kind);
        Assert.StartsWith("DATEADD(datepart, number, date)\n", item.Documentation);
        Assert.True(item.Retrigger); // reopens on the date parts
    }

    [Fact]
    public void The_first_argument_of_dateadd_lists_the_date_parts()
    {
        var list = Complete("select DATEADD(|");
        var first = list.Items.OrderBy(i => i.Priority).First();
        Assert.Equal((CandidateKind.DatePart, "DAY, "), (first.Kind, first.InsertText));
        Assert.Equal("MONTH, ", Best(Complete("select DATEDIFF(mo|")).InsertText);
        Assert.DoesNotContain(Complete("select DATEADD(DAY, |").Items, i => i.Kind == CandidateKind.DatePart);
    }

    [Theory]
    [InlineData("select CAST(x AS |")]
    [InlineData("select TRY_CAST(x as nv|")]
    [InlineData("select CONVERT(|")]
    [InlineData("declare @d |")]
    [InlineData("declare @d AS |")]
    [InlineData("create table #t (Id |")]
    [InlineData("create table dbo.T (Id INT, Name |")]
    [InlineData("declare @t table (Id INT, Code |")]
    public void Data_types_where_a_type_belongs(string sql) =>
        Assert.Equal(ClauseKind.DataType, Complete(sql).Context.Clause);

    [Theory]
    [InlineData("insert into dbo.T (|")]
    [InlineData("select CONVERT(INT, |")]
    [InlineData("select CAST(x AS INT) AS |")]
    public void No_data_types_elsewhere(string sql) =>
        Assert.NotEqual(ClauseKind.DataType, Complete(sql).Context.Clause);

    [Fact]
    public void Sized_types_leave_the_caret_in_the_parentheses()
    {
        var nvarchar = Complete("declare @name NVA|").Items.Where(i => i.Kind == CandidateKind.DataType && i.FilterText == "NVARCHAR").Select(Written).ToArray();
        Assert.Equal(new[] { "NVARCHAR(|)", "NVARCHAR(MAX)|" }, nvarchar);
    }

    [Fact]
    public void The_call_at_the_caret_is_known()
    {
        var call = ContextAnalyzer.Analyze("select DATEADD(DAY, 1, ", 23).Call;
        Assert.Equal(("DATEADD", 2, 7), (call!.Name, call.Argument, call.Start));
        Assert.Null(ContextAnalyzer.Analyze("select 1 + ", 11).Call);
    }
}
