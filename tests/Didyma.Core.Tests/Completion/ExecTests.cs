using System;
using System.Collections.Generic;
using System.Linq;
using Didyma.Core.Catalog;
using Didyma.Core.Completion;
using Didyma.Core.Expansion;
using Didyma.Core.Matching;
using Didyma.Core.Parsing;
using Xunit;

namespace Didyma.Core.Tests.Completion;

public class ExecTests
{
    private static readonly DatabaseCatalog Sales = new("Sales",
        new[]
        {
            new DbObject("dbo", "GetOrders", ObjectKind.Procedure, Array.Empty<ColumnInfo>(), null,
                new[] { new ParameterInfo("@CustomerId", "INT", false), new ParameterInfo("@From", "DATE", false), new ParameterInfo("@Total", "MONEY", true) }),
            new DbObject("report", "Daily", ObjectKind.Procedure, Array.Empty<ColumnInfo>(), null, Array.Empty<ParameterInfo>()),
            new DbObject("dbo", "Orders", ObjectKind.Table, new[] { new ColumnInfo("OrderId", "INT", false, true, true) }),
        },
        Array.Empty<ForeignKey>());

    private sealed class SalesOnly : ICatalogSource
    {
        public IReadOnlyList<string>? Databases => new[] { "Sales" };
        public IReadOnlyList<string>? LinkedServers => Array.Empty<string>();
        public DatabaseCatalog? GetDatabase(string name) => name == "Sales" ? Sales : null;
        public IReadOnlyList<string>? GetLinkedDatabases(string server) => null;
        public DatabaseCatalog? GetLinkedDatabase(string server, string database) => null;
        public IReadOnlyList<ColumnInfo>? GetLinkedColumns(string server, string database, string schema, string table) => null;
    }

    private static CompletionList Complete(string sql)
    {
        var caret = sql.IndexOf('|');
        return CompletionEngine.Complete(sql.Remove(caret, 1), caret, new SalesOnly(), "Sales");
    }

    private static string Best(CompletionList list) => list.Items
        .Where(i => NameMatcher.Score(list.Context.Prefix, i.FilterText) > 0)
        .OrderByDescending(i => NameMatcher.Score(list.Context.Prefix, i.FilterText))
        .ThenBy(i => i.Priority).First().InsertText;

    [Theory]
    [InlineData("EXEC |")]
    [InlineData("exec @status = |")]
    [InlineData("EXECUTE GetO|")]
    public void Exec_lists_procedures(string sql)
    {
        var list = Complete(sql);
        Assert.Equal(ClauseKind.Procedure, list.Context.Clause);
        Assert.Contains(list.Items, i => i.InsertText == "dbo.GetOrders" && i.Kind == CandidateKind.Procedure);
        Assert.Contains(list.Items, i => i.InsertText == "sp_help");
        Assert.DoesNotContain(list.Items, i => i.InsertText.Contains("Orders") && i.Kind == CandidateKind.Table);
    }

    [Fact]
    public void Exec_with_a_schema_lists_its_procedures() =>
        Assert.Equal("Daily", Best(Complete("EXEC report.|")));

    [Fact]
    public void Named_arguments_offer_the_parameters_not_written_yet()
    {
        var first = Complete("EXEC dbo.GetOrders @|");
        Assert.Equal(new[] { "@CustomerId = ", "@From = ", "@Total = " }, first.Items.Select(i => i.InsertText));
        Assert.Equal("MONEY OUTPUT", first.Items.Last().Detail);

        var next = Complete("EXEC dbo.GetOrders @CustomerId = 1, @|");
        Assert.Equal(new[] { "@From = ", "@Total = " }, next.Items.Select(i => i.InsertText));

        Assert.Equal("@objname = ", Best(Complete("EXEC sp_help @|")));
    }

    [Fact]
    public void A_value_after_equals_offers_variables_not_parameters()
    {
        var list = Complete("DECLARE @Customer INT;\nEXEC dbo.GetOrders @CustomerId = @|");
        Assert.Contains(list.Items, i => i.InsertText == "@Customer");
        Assert.DoesNotContain(list.Items, i => i.InsertText == "@From = ");
    }

    [Fact]
    public void The_argument_at_the_caret_is_known()
    {
        var exec = ContextAnalyzer.Analyze("EXEC dbo.GetOrders 1, '2024-01-01', ", 37).Exec;
        Assert.Equal(new[] { "dbo", "GetOrders" }, exec!.Name);
        Assert.Equal(2, exec.Argument);
    }

    [Fact]
    public void Tab_writes_the_named_parameters()
    {
        const string sql = "EXEC dbo.GetOrders";
        var edit = TabExpander.TryExpand(sql, sql.Length, new SalesOnly(), "Sales");
        Assert.NotNull(edit);
        var result = sql.Remove(edit!.Start, edit.Length).Insert(edit.Start, edit.NewText);
        Assert.Equal("EXEC dbo.GetOrders\n    @CustomerId = NULL,     -- INT\n    @From = NULL,           -- DATE\n    @Total = @Total OUTPUT  -- MONEY", result);
        Assert.Equal("NULL", result.Substring(edit.SelectionStart, edit.SelectionLength));
        Assert.Equal("write the 3 parameters", edit.Hint);

        Assert.Null(TabExpander.TryExpand("EXEC dbo.GetOrders 1", 20, new SalesOnly(), "Sales"));
        Assert.Null(TabExpander.TryExpand("EXEC report.Daily", 17, new SalesOnly(), "Sales"));
    }
}
