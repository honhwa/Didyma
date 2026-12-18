using System;
using System.Linq;
using System.Text.RegularExpressions;
using Didyma.Core.Search;
using Xunit;

namespace Didyma.Core.Tests.Search;

public class CodeIndexSqlTests
{
    [Fact]
    public void Modules_sets_read_uncommitted_and_reads_every_kind_of_code()
    {
        var sql = CodeIndexSql.Modules;
        Assert.Contains("READ UNCOMMITTED", sql);
        Assert.Contains("sys.sql_modules", sql);
        Assert.Contains("parent_class = 0", sql);
        Assert.Contains("sys.check_constraints", sql);
        Assert.Contains("sys.default_constraints", sql);
        Assert.Contains("sys.computed_columns", sql);
    }

    [Fact]
    public void ModifyDates_covers_the_same_sources_without_definitions()
    {
        var sql = CodeIndexSql.ModifyDates;
        Assert.Contains("READ UNCOMMITTED", sql);
        Assert.Contains("parent_class = 0", sql);
        Assert.Contains("sys.check_constraints", sql);
        Assert.Contains("sys.default_constraints", sql);
        Assert.Contains("sys.computed_columns", sql);
        Assert.DoesNotContain("definition", sql);
    }

    [Fact]
    public void ModifyDates_lists_only_ddl_triggers_with_t_sql_as_modules_does()
    {
        // A CLR DDL trigger (type TA) has no sys.sql_modules row: listed by ModifyDates alone, every refresh would see it as new.
        Assert.Contains("sys.sql_modules", CodeIndexSql.ModifyDates);
    }

    [Fact]
    public void Jobs_reads_sysjobs_and_sysjobsteps()
    {
        var sql = CodeIndexSql.Jobs;
        Assert.Contains("READ UNCOMMITTED", sql);
        Assert.Contains("msdb.dbo.sysjobs", sql);
        Assert.Contains("msdb.dbo.sysjobsteps", sql);
    }

    [Fact]
    public void ModulesById_is_just_the_isolation_statement_for_no_ids()
    {
        var sql = CodeIndexSql.ModulesById(Array.Empty<long>());
        Assert.DoesNotContain("SELECT", sql);
        Assert.Contains("READ UNCOMMITTED", sql);
    }

    [Fact]
    public void ModulesById_filters_by_id_and_batches_at_500()
    {
        var sql = CodeIndexSql.ModulesById(Enumerable.Range(1, 1200).Select(i => (long)i));
        Assert.Equal(3, Regex.Matches(sql, @"WHERE object_id IN \(").Count);
        Assert.Contains("1,2,3", sql);
    }

    [Fact]
    public void ModulesById_deduplicates_ids()
    {
        var sql = CodeIndexSql.ModulesById(new long[] { 1, 1, 1 });
        Assert.Single(Regex.Matches(sql, @"WHERE object_id IN \("));
    }

    [Fact]
    public void ModulesById_casts_object_id_to_bigint_so_the_computed_column_formula_cannot_overflow_int()
    {
        Assert.Contains("CAST(tbl.object_id AS bigint) * 65536", CodeIndexSql.Modules);
        Assert.Contains("CAST(tbl.object_id AS bigint) * 65536", CodeIndexSql.ModifyDates);
    }
}
