using System;
using System.Linq;
using Didyma.Core.Completion;
using Didyma.Core.Matching;
using Didyma.Core.Parsing;
using Xunit;

namespace Didyma.Core.Tests.Completion;

public class ValueListTests
{
    private static CompletionList Complete(string sql, bool invoked = false)
    {
        var caret = sql.IndexOf('|');
        return CompletionEngine.Complete(sql.Remove(caret, 1), caret, EmptyCatalog.Instance, null, invoked: invoked);
    }

    private static CompletionCandidate Best(CompletionList list) => list.Items
        .Where(i => NameMatcher.Score(list.Context.Prefix, i.FilterText) > 0)
        .OrderByDescending(i => NameMatcher.Score(list.Context.Prefix, i.FilterText))
        .ThenBy(i => i.Priority).First();

    /// <summary>The whole text after committing the best item, with | where the caret ends up.</summary>
    private static string Committed(string sql)
    {
        var list = Complete(sql);
        var item = Best(list);
        var text = sql.Remove(sql.IndexOf('|'), 1);
        var c = list.Context;
        return text.Remove(c.ReplaceStart, c.ReplaceLength).Insert(c.ReplaceStart, item.InsertText + "|");
    }

    [Theory]
    [InlineData("select SERVERPROPERTY('|')", "ProductVersion")]
    [InlineData("select SERVERPROPERTY('|", "Edition")]
    [InlineData("select DATABASEPROPERTYEX('Shop', '|')", "Recovery")]
    [InlineData("select OBJECTPROPERTY(OBJECT_ID('dbo.Orders'), '|')", "IsUserTable")]
    [InlineData("select OBJECTPROPERTYEX(OBJECT_ID(N'dbo.Orders', 'U'), N'|')", "Cardinality")]
    [InlineData("select COLUMNPROPERTY(OBJECT_ID('dbo.Orders'), 'OrderId', '|')", "IsIdentity")]
    [InlineData("select INDEXPROPERTY(OBJECT_ID('dbo.Orders'), 'PK_Orders', '|')", "IsClustered")]
    [InlineData("select TYPEPROPERTY('dbo.Amount', '|')", "Precision")]
    [InlineData("select FILEPROPERTY('Shop_Data', '|')", "SpaceUsed")]
    [InlineData("select CONNECTIONPROPERTY('|')", "client_net_address")]
    [InlineData("select SESSIONPROPERTY('|')", "ANSI_NULLS")]
    [InlineData("select SYSDATETIMEOFFSET() AT TIME ZONE '|'", "Turkey Standard Time")]
    [InlineData("select o.OrderDate at time zone '|", "UTC")]
    [InlineData("select * from dbo.Orders OPTION (USE HINT ('|'))", "DISABLE_PARAMETER_SNIFFING")]
    [InlineData("select * from dbo.Orders OPTION (RECOMPILE, USE HINT ('DISABLE_PARAMETER_SNIFFING', '|'))", "ENABLE_QUERY_OPTIMIZER_HOTFIXES")]
    [InlineData("DBCC |", "CHECKDB")]
    [InlineData("dbcc |", "SHOW_STATISTICS")]
    public void A_special_argument_lists_its_values(string sql, string expected)
    {
        var list = Complete(sql);
        Assert.Equal(ClauseKind.ValueList, list.Context.Clause);
        Assert.Contains(list.Items, i => i.Kind == CandidateKind.Value && i.DisplayText == expected && i.Detail is { Length: > 0 });
        Assert.Equal(list.Items.Count, list.Items.Select(i => i.DisplayText).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(list.Items.Count, Complete(sql, invoked: true).Items.Count); // Ctrl+Space too
    }

    [Theory]
    [InlineData("select SERVERPROPERTY('Edi|')", "Edition")]
    [InlineData("select SERVERPROPERTY('prodv|')", "ProductVersion")]
    [InlineData("select x AT TIME ZONE 'Turkey S|'", "Turkey Standard Time")]
    [InlineData("select * from dbo.Orders OPTION (USE HINT ('FORCE_LEG|'))", "FORCE_LEGACY_CARDINALITY_ESTIMATION")]
    [InlineData("DBCC show_s|", "SHOW_STATISTICS")]
    public void Typing_filters_the_list(string sql, string expected) =>
        Assert.Equal(expected, Best(Complete(sql)).DisplayText);

    [Theory]
    [InlineData("select SERVERPROPERTY('Edi|')", "select SERVERPROPERTY('Edition|')")]
    [InlineData("select SERVERPROPERTY(N'Edi|')", "select SERVERPROPERTY(N'Edition|')")]
    [InlineData("select SERVERPROPERTY('Edi|", "select SERVERPROPERTY('Edition'|")]
    [InlineData("select SERVERPROPERTY('Edi|)", "select SERVERPROPERTY('Edition'|)")]
    [InlineData("select SERVERPROPERTY('Edi|\nselect 'x'", "select SERVERPROPERTY('Edition'|\nselect 'x'")]
    [InlineData("select x AT TIME ZONE 'Turkey S|", "select x AT TIME ZONE 'Turkey Standard Time'|")]
    [InlineData("DBCC CHECKD|", "DBCC CHECKDB|")]
    public void Picking_a_value_writes_the_name_and_a_missing_closing_quote(string sql, string committed) =>
        Assert.Equal(committed, Committed(sql));

    [Theory]
    [InlineData("select 'Edi|'")]
    [InlineData("select * from dbo.Orders where Name = '|")]
    [InlineData("select CONCAT('|')")]
    [InlineData("select SERVERPROPERTY('Edition') + '|'")]
    [InlineData("select DATABASEPROPERTYEX('|')")]
    [InlineData("select OBJECTPROPERTY('|')")]
    [InlineData("select SERVERPROPERTY('\n|')")]
    [InlineData("-- select SERVERPROPERTY('|')")]
    [InlineData("/* DBCC | */")]
    [InlineData("print 'DBCC |'")]
    [InlineData("select 'AT TIME ZONE |'")]
    public void Ordinary_strings_and_comments_list_nothing(string sql)
    {
        var list = Complete(sql, invoked: true);
        Assert.True(list.Context.InsideStringOrComment);
        Assert.Empty(list.Items);
    }

    [Theory]
    [InlineData("select SERVERPROPERTY('Edition'|)")]
    [InlineData("DBCC CHECKDB |")]
    [InlineData("DBCC CHECKDB(|")]
    public void Past_the_value_the_list_is_gone(string sql) =>
        Assert.DoesNotContain(Complete(sql).Items, i => i.Kind == CandidateKind.Value);

    [Fact]
    public void Use_hint_reopens_the_list_on_the_hint_names()
    {
        var item = Assert.Single(Complete("select * from dbo.Orders option (|").Items, i => i.DisplayText == "USE HINT");
        Assert.Equal("USE HINT ('", item.InsertText);
        Assert.True(item.Retrigger);
    }
}
