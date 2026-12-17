using System.Linq;
using Didyma.Core.Navigation;
using Xunit;

namespace Didyma.Core.Tests.Navigation;

public class OccurrencesTests
{
    /// <summary>The highlighted texts for the caret at "|".</summary>
    private static string[] Highlights(string sql)
    {
        var caret = sql.IndexOf('|');
        var text = sql.Remove(caret, 1);
        return Occurrences.Find(text, caret).Select(s => text.Substring(s.Start, s.Length)).ToArray();
    }

    [Fact]
    public void An_alias_highlights_its_definition_and_every_use()
    {
        Assert.Equal(new[] { "O", "O", "O", "O" }, Highlights("SELECT O.Id, O.Total FROM Sales.Orders AS |O WHERE O.Id > 1"));
    }

    [Fact]
    public void Variables_match_whatever_their_case()
    {
        Assert.Equal(new[] { "@Total", "@total", "@TOTAL" }, Highlights("DECLARE @Total INT; SET @total = 1; SELECT @TOTAL|"));
    }

    [Fact]
    public void Strings_and_comments_are_left_out()
    {
        Assert.Equal(new[] { "Name", "Name" }, Highlights("SELECT Na|me FROM dbo.Product -- Name\nWHERE Name = 'Name'"));
    }

    [Fact]
    public void Bracketed_and_quoted_forms_are_the_same_name()
    {
        Assert.Equal(new[] { "[Order Id]", "\"Order Id\"" }, Highlights("SELECT [Order| Id] FROM dbo.Orders WHERE \"Order Id\" = 1"));
    }

    [Theory]
    [InlineData("SEL|ECT Id FROM dbo.Orders WHERE Id = 1")]      // a keyword
    [InlineData("SELECT Id| FROM dbo.Orders\nGO\nSELECT Id FROM dbo.Orders")] // the other use is in another batch
    [InlineData("SELECT 'Id|' FROM dbo.Orders WHERE Id = 1")]    // inside a string
    public void Nothing_is_highlighted_without_a_second_use_of_a_name(string sql)
    {
        Assert.Empty(Highlights(sql));
    }
}
