using System;
using System.Linq;
using Didyma.Core.Catalog;
using Didyma.Core.Completion;
using Didyma.Core.Snippets;
using Xunit;

namespace Didyma.Core.Tests.Completion;

public class StatementCompletionTests
{
    private static CompletionList Complete(string sql, bool invoked = false)
    {
        var caret = sql.IndexOf('|');
        return CompletionEngine.Complete(sql.Remove(caret, 1), caret, EmptyCatalog.Instance, null, DefaultSnippets.All, invoked);
    }

    [Theory]
    [InlineData("|", true)]
    [InlineData("|", false)]
    [InlineData("select 1\n    crea|", false)]
    [InlineData("select * from dbo.T t\n|", true)]
    [InlineData("select * from dbo.T |", true)]
    public void A_statement_start_offers_snippets_and_keywords(string sql, bool invoked)
    {
        var items = Complete(sql, invoked).Items;
        Assert.Contains(items, i => i.Kind == CandidateKind.Snippet && i.DisplayText == "createtemp" && i.Snippet is not null && i.Detail == "Temp tables and variables");
        Assert.Contains(items, i => i.Kind == CandidateKind.Keyword && i.InsertText == "SELECT ");
    }

    [Theory]
    [InlineData("select * from dbo.T |")]
    [InlineData("select 1 |")]
    public void Typing_mid_line_where_no_list_belongs_stays_quiet(string sql) => Assert.Empty(Complete(sql).Items);

    [Fact]
    public void Snippets_come_before_keywords_grouped_by_category()
    {
        var items = Complete("|", invoked: true).Items;
        var firstKeyword = items.ToList().FindIndex(i => i.Kind == CandidateKind.Keyword);
        Assert.True(items.Take(firstKeyword).All(i => i.Kind == CandidateKind.Snippet));
        Assert.True(items.Max(i => i.Kind == CandidateKind.Snippet ? i.Priority : 0) < items.Min(i => i.Kind == CandidateKind.Keyword ? i.Priority : int.MaxValue));
    }

    [Fact]
    public void A_rendered_snippet_takes_the_indent_and_newline_and_finds_its_cursor()
    {
        var (text, cursor) = new Snippet("x", "", "BEGIN\n    $cursor$\nEND;").Render("  ", "\r\n");
        Assert.Equal("BEGIN\r\n      \r\n  END;", text);
        Assert.Equal("BEGIN\r\n      ".Length, cursor);
    }
}
