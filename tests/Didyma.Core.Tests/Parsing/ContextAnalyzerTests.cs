using System.Linq;
using Didyma.Core.Parsing;
using Xunit;

namespace Didyma.Core.Tests.Parsing;

public class ContextAnalyzerTests
{
    /// <summary>Analyzes <paramref name="sql"/> with the caret where the "|" marker is.</summary>
    private static CaretContext At(string sql)
    {
        var caret = sql.IndexOf('|');
        return ContextAnalyzer.Analyze(sql.Remove(caret, 1), caret);
    }

    [Fact]
    public void Plain_word_after_from_is_a_table_source()
    {
        var ctx = At("select * from WWIS|");
        Assert.Equal(ClauseKind.TableSource, ctx.Clause);
        Assert.Empty(ctx.Qualifiers);
        Assert.Equal("WWIS", ctx.Prefix);
        Assert.Equal(14, ctx.ReplaceStart);
        Assert.Equal(4, ctx.ReplaceLength);
    }

    [Fact]
    public void Qualified_name_splits_into_qualifiers_and_prefix()
    {
        var ctx = At("select * from Db.dbo.Pro|");
        Assert.Equal(ClauseKind.TableSource, ctx.Clause);
        Assert.Equal(new[] { "Db", "dbo" }, ctx.Qualifiers);
        Assert.Equal("Pro", ctx.Prefix);
    }

    [Fact]
    public void Trailing_dot_gives_an_empty_prefix()
    {
        var ctx = At("select * from WideWorldImportersSales.|");
        Assert.Equal(new[] { "WideWorldImportersSales" }, ctx.Qualifiers);
        Assert.Equal("", ctx.Prefix);
        Assert.Equal(0, ctx.ReplaceLength);
    }

    [Fact]
    public void Bracketed_parts_are_unbracketed_and_the_span_starts_at_the_bracket()
    {
        var sql = "select * from [My Db].[dbo].[Ta|";
        var ctx = At(sql);
        Assert.Equal(new[] { "My Db", "dbo" }, ctx.Qualifiers);
        Assert.Equal("Ta", ctx.Prefix);
        Assert.Equal(sql.IndexOf("[Ta"), ctx.ReplaceStart);
        Assert.Equal(3, ctx.ReplaceLength);
    }

    [Theory]
    [InlineData("select * from A a JOIN |")]
    [InlineData("select * from A a left outer join |")]
    [InlineData("select * from A a INNER JOIN Pro|")]
    public void Word_after_join_is_a_join(string sql) => Assert.Equal(ClauseKind.Join, At(sql).Clause);

    [Theory]
    [InlineData("update |")]
    [InlineData("insert into |")]
    [InlineData("delete from |")]
    [InlineData("truncate table |")]
    [InlineData("merge into T as t using |")]
    [InlineData("select * from A a, |")]
    [InlineData("select * from A a, B b, |")]
    public void Table_positions_are_table_sources(string sql) => Assert.Equal(ClauseKind.TableSource, At(sql).Clause);

    [Theory]
    [InlineData("select * from |", true)]
    [InlineData("select * from A a join |", true)]
    [InlineData("select * from A a, |", true)]
    [InlineData("merge into |", true)]
    [InlineData("merge into T as t using |", true)]
    [InlineData("insert into |", false)]
    [InlineData("update |", false)]
    [InlineData("delete from |", false)]
    [InlineData("truncate table |", false)]
    [InlineData("select a into |", false)]
    public void Knows_where_an_alias_is_allowed(string sql, bool allowed) => Assert.Equal(allowed, At(sql).AliasAllowed);

    [Theory]
    [InlineData("select |")]
    [InlineData("select a, |")]
    [InlineData("select * from T t where |")]
    [InlineData("select * from T t where t.a = 1 and |")]
    [InlineData("select * from A a join B b on |")]
    [InlineData("select * from A a join B b on b.x = |")]
    [InlineData("select * from T t order by |")]
    [InlineData("update T set |")]
    [InlineData("select count(|")]
    public void Expression_positions_are_columns(string sql) => Assert.Equal(ClauseKind.Column, At(sql).Clause);

    [Theory]
    [InlineData("select * from dbo.T |")]
    [InlineData("select 1 |")]
    [InlineData("|")]
    public void Positions_without_a_list_are_none(string sql) => Assert.Equal(ClauseKind.None, At(sql).Clause);

    [Theory]
    [InlineData("select 'from WWIS|'")]
    [InlineData("-- from WWIS|")]
    [InlineData("/* from WWIS| */")]
    public void Strings_and_comments_are_flagged(string sql) => Assert.True(At(sql).InsideStringOrComment);

    [Fact]
    public void Alias_defined_after_the_caret_is_in_scope()
    {
        var ctx = At("SELECT PV.| FROM dbo.ProductVariant AS PV");
        Assert.Equal(ClauseKind.Column, ctx.Clause);
        Assert.Equal(new[] { "PV" }, ctx.Qualifiers);
        var table = Assert.Single(ctx.TablesInScope);
        Assert.Equal(("dbo", "ProductVariant", "PV"), (table.Schema, table.Name, table.Alias));
    }

    [Fact]
    public void Collects_every_table_shape_in_the_batch()
    {
        var ctx = At("select * from Srv.Db.dbo.A a join Db2..B as b on b.x = a.x, C | cross apply dbo.fn(1) f where 1 = 1");
        var tables = ctx.TablesInScope.Select(t => (t.Server, t.Database, t.Schema, t.Name, t.Alias)).ToArray();
        Assert.Contains(("Srv", "Db", "dbo", "A", "a"), tables);
        Assert.Contains(((string?)null, "Db2", (string?)null, "B", "b"), tables);
        Assert.Contains(((string?)null, (string?)null, (string?)null, "C", (string?)null), tables);
    }

    [Fact]
    public void Table_hints_are_not_aliases()
    {
        var ctx = At("select * from dbo.T with (nolock) where |");
        Assert.Null(Assert.Single(ctx.TablesInScope).Alias);
    }

    [Fact]
    public void Go_separates_batches()
    {
        var ctx = At("select * from dbo.Old o\nGO\nselect | from dbo.New n");
        var table = Assert.Single(ctx.TablesInScope);
        Assert.Equal("New", table.Name);
    }

    [Fact]
    public void Last_use_above_the_caret_wins_across_batches()
    {
        var ctx = At("use [First]\nGO\nUSE XYEcomStoreFront\nGO\nselect * from |\nuse Later");
        Assert.Equal("XYEcomStoreFront", ctx.UseDatabase);
    }
}
