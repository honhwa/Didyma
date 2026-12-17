using System;
using System.Globalization;
using System.IO;
using System.Linq;
using Didyma.Core.Insights;
using Xunit;

namespace Didyma.Core.Tests.Insights;

/// <summary>Plans captured from SQL Server 2025 LocalDB (Express) on a made-up cargo schema; see Samples.</summary>
public class PlanAnalyzerTests
{
    internal static string Sample(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Insights", "Samples", name));

    private static PlanAnalysis Analyze(string name) => PlanAnalyzer.Analyze(Sample(name), CultureInfo.InvariantCulture);

    [Fact]
    public void A_missing_index_comes_first_with_its_create_index_and_the_scan_it_would_replace()
    {
        var analysis = Analyze("missing-index.sqlplan");

        Assert.False(analysis.IsActual);
        Assert.Equal("SELECT ManifestId, WeightKg FROM dbo.CargoManifest WHERE Destination = 'SIN' AND Origin = 'AMS'", Assert.Single(analysis.Statements));
        var index = analysis.Findings[0];
        Assert.Equal((FindingKind.MissingIndex, "Missing index on dbo.CargoManifest", 1, 0, "Clustered Index Scan"),
            (index.Kind, index.Title, index.Statement, index.NodeId!.Value, index.Operator));
        Assert.Equal("CREATE NONCLUSTERED INDEX [IX_CargoManifest_Origin_Destination] ON [InsightsScratch].[dbo].[CargoManifest] ([Origin], [Destination]) INCLUDE ([WeightKg]);", index.Fix);
        Assert.Contains("by 98%", index.Advice);

        var scan = Assert.Single(analysis.Findings, f => f.Kind == FindingKind.Scan);
        Assert.Equal("Clustered Index Scan of dbo.CargoManifest reads about 500,000 rows", scan.Title);
        Assert.StartsWith("The missing index suggested for this table", scan.Advice);
    }

    [Fact]
    public void An_implicit_conversion_names_the_column_the_type_and_the_operator_once()
    {
        var analysis = Analyze("implicit-conversion.sqlplan");

        var convert = Assert.Single(analysis.Findings, f => f.Kind == FindingKind.ImplicitConversion);
        Assert.Equal("Implicit conversion of FlightCode to nvarchar(10)", convert.Title);
        Assert.Equal((3, "Index Scan"), (convert.NodeId!.Value, convert.Operator));
        Assert.Contains("seek an index on it", convert.Advice);

        var lookup = Assert.Single(analysis.Findings, f => f.Kind == FindingKind.Lookup);
        Assert.Equal("Key Lookup on dbo.CargoManifest, about 125 executions", lookup.Title);
        Assert.Equal("Add LoadedAt to the INCLUDE list of [IX_CargoManifest_FlightCode] so the seek covers the query without a lookup per row.", lookup.Advice);
    }

    [Fact]
    public void A_key_lookup_in_an_actual_plan_counts_its_executions()
    {
        var analysis = Analyze("key-lookup-actual.sqlplan");

        Assert.True(analysis.IsActual);
        var lookup = Assert.Single(analysis.Findings);
        Assert.Equal((FindingKind.Lookup, "Key Lookup on dbo.CargoManifest, 125 executions", 4), (lookup.Kind, lookup.Title, lookup.NodeId!.Value));
        Assert.Contains("Add WeightKg, LoadedAt to the INCLUDE list of [IX_CargoManifest_FlightCode]", lookup.Advice);
    }

    [Fact]
    public void A_heap_run_of_two_statements_its_rid_lookup_and_its_table_scan()
    {
        // STATISTICS XML returns one document per statement; SSMS shows them as Query 1 and Query 2.
        var analysis = PlanAnalyzer.Analyze(new[] { Sample("rid-lookup-actual.sqlplan"), Sample("table-scan-actual.sqlplan") }, CultureInfo.InvariantCulture);

        Assert.True(analysis.IsActual);
        Assert.Equal(new[] { "SELECT [ShiftId],[Notes] FROM [dbo].[CrewShift] WHERE [CrewCode]=@1", "SELECT COUNT(*) FROM [dbo].[CrewShift] WHERE [Base]=@1" }, analysis.Statements);
        var lookup = Assert.Single(analysis.Findings, f => f.Kind == FindingKind.Lookup);
        Assert.Equal((1, 4, "RID Lookup on dbo.CrewShift, 50 executions"), (lookup.Statement, lookup.NodeId!.Value, lookup.Title));
        Assert.Equal("Add ShiftId, Notes to the INCLUDE list of [IX_CrewShift_CrewCode] so the seek covers the query without a lookup per row.", lookup.Advice);

        var scan = Assert.Single(analysis.Findings, f => f.Kind == FindingKind.Scan);
        Assert.Equal((2, 2, "Table Scan of dbo.CrewShift reads 150,000 rows"), (scan.Statement, scan.NodeId!.Value, scan.Title));
        Assert.Equal("CREATE NONCLUSTERED INDEX [IX_CrewShift_Base] ON [InsightsScratch].[dbo].[CrewShift] ([Base]);",
            Assert.Single(analysis.Findings, f => f.Kind == FindingKind.MissingIndex).Fix);
    }

    [Fact]
    public void A_sort_spill_and_the_estimate_behind_it()
    {
        var analysis = Analyze("sort-spill-actual.sqlplan");

        var spill = Assert.Single(analysis.Findings, f => f.Kind == FindingKind.Spill);
        Assert.Equal(("Sort spilled to tempdb (level 2, 134 MB written)", 0), (spill.Title, spill.NodeId!.Value));
        Assert.Equal("It was sized for 63 estimated rows but got 499,945: fix that estimate (statistics, parameter values) so the memory grant fits.", spill.Advice);

        // The scan is where the estimate goes wrong; the sort above it only inherits it.
        var estimate = Assert.Single(analysis.Findings, f => f.Kind == FindingKind.RowEstimate);
        Assert.Equal(("Clustered Index Scan of dbo.CargoManifest: estimated 63 rows, got 499,945 (7,914x)", 1), (estimate.Title, estimate.NodeId!.Value));
        Assert.Equal("The plan was compiled for @w = (2999.50) but ran with (0.00): if the values vary this much, consider OPTION (RECOMPILE).", estimate.Advice);
        Assert.Contains(analysis.Findings, f => f.Kind == FindingKind.MissingIndex);
    }

    [Fact]
    public void A_hash_spill()
    {
        var spill = Assert.Single(Analyze("hash-spill-actual.sqlplan").Findings, f => f.Kind == FindingKind.Spill);
        Assert.Equal(("Hash Match spilled to tempdb (level 1, 68 MB written)", 2), (spill.Title, spill.NodeId!.Value));
    }

    [Fact]
    public void An_excessive_memory_grant()
    {
        var analysis = Analyze("excessive-grant-actual.sqlplan");

        var grant = Assert.Single(analysis.Findings, f => f.Kind == FindingKind.MemoryGrant);
        Assert.Equal(("Excessive Grant: 107 MB granted, 24 KB used", 0, "Sort"), (grant.Title, grant.NodeId!.Value, grant.Operator));
        Assert.StartsWith("The grant was sized for far more rows than came", grant.Advice);
        Assert.Contains(analysis.Findings, f => f.Kind == FindingKind.RowEstimate && f.Title.EndsWith("estimated 499,937 rows, got 55 (9,090x)", StringComparison.Ordinal));
    }

    [Fact]
    public void A_join_without_a_predicate_and_a_missing_index_suggested_twice_listed_once()
    {
        var analysis = Analyze("no-join-predicate.sqlplan");

        var join = Assert.Single(analysis.Findings, f => f.Kind == FindingKind.NoJoinPredicate);
        Assert.Equal(("Nested Loops joins without a predicate", 0), (join.Title, join.NodeId!.Value));
        Assert.Single(analysis.Findings, f => f.Kind == FindingKind.MissingIndex);
    }

    [Fact]
    public void A_clean_plan_has_nothing_to_say()
    {
        var analysis = Analyze("clean.sqlplan");
        Assert.Empty(analysis.Findings);
        Assert.Single(analysis.Statements);
    }

    [Fact]
    public void Findings_are_ranked_by_cost_and_statements_numbered_across_documents()
    {
        var analysis = PlanAnalyzer.Analyze(new[] { Sample("clean.sqlplan"), Sample("missing-index.sqlplan") }, CultureInfo.InvariantCulture);

        Assert.Equal(2, analysis.Statements.Count);
        Assert.All(analysis.Findings, f => Assert.Equal(2, f.Statement));
        Assert.Equal(analysis.Findings.OrderByDescending(f => f.Cost).Select(f => f.Title), analysis.Findings.Select(f => f.Title));
    }

    [Fact]
    public void Parallelism_skew_is_reported_where_it_starts()
    {
        // LocalDB (Express) makes no parallel plans, so this one is written by hand in the shape SQL Server uses.
        static string Threads(params long[] rows) => "<RunTimeInformation>" +
            string.Concat(rows.Select((r, i) => $"<RunTimeCountersPerThread Thread=\"{i + 1}\" ActualRows=\"{r}\" ActualRowsRead=\"{r}\" ActualExecutions=\"1\" />")) +
            "</RunTimeInformation>";
        var xml = $@"<ShowPlanXML xmlns=""{PlanAnalyzer.Namespace}"" Version=""1.599"" Build=""17.0.4025.3""><BatchSequence><Batch><Statements>
<StmtSimple StatementText=""SELECT MAX(x.rn) FROM (SELECT ROW_NUMBER() OVER (PARTITION BY Kind ORDER BY WeightKg) AS rn FROM dbo.CargoManifest) AS x"" StatementId=""1"" StatementSubTreeCost=""20.5"">
<QueryPlan DegreeOfParallelism=""4"">
 <RelOp NodeId=""0"" PhysicalOp=""Sort"" LogicalOp=""Sort"" EstimateRows=""500000"" EstimatedTotalSubtreeCost=""20.5"" Parallel=""1"">{Threads(485000, 5000, 5000, 5000)}
  <Sort Distinct=""0"">
   <RelOp NodeId=""1"" PhysicalOp=""Parallelism"" LogicalOp=""Repartition Streams"" EstimateRows=""500000"" EstimatedTotalSubtreeCost=""9.1"" Parallel=""1"">{Threads(485000, 5000, 5000, 5000)}
    <Parallelism PartitioningType=""Hash"">
     <RelOp NodeId=""2"" PhysicalOp=""Clustered Index Scan"" LogicalOp=""Clustered Index Scan"" EstimateRows=""500000"" TableCardinality=""500000"" EstimatedTotalSubtreeCost=""7.9"" Parallel=""1"">{Threads(125000, 125000, 125000, 125000)}
      <IndexScan><Object Database=""[InsightsScratch]"" Schema=""[dbo]"" Table=""[CargoManifest]"" Index=""[PK_CargoManifest]"" IndexKind=""Clustered"" /></IndexScan>
     </RelOp>
    </Parallelism>
   </RelOp>
  </Sort>
 </RelOp>
</QueryPlan></StmtSimple></Statements></Batch></BatchSequence></ShowPlanXML>";

        var analysis = PlanAnalyzer.Analyze(xml, CultureInfo.InvariantCulture);

        var skew = Assert.Single(analysis.Findings, f => f.Kind == FindingKind.ParallelSkew);
        Assert.Equal(("Parallelism: one of 4 threads handled 97% of the rows", 1), (skew.Title, skew.NodeId!.Value));
        Assert.Contains(analysis.Findings, f => f.Kind == FindingKind.Scan && f.Title == "Clustered Index Scan of dbo.CargoManifest reads 500,000 rows");
    }

    [Theory]
    [InlineData("SELECT 1")]
    [InlineData("<html><body /></html>")]
    [InlineData("<!DOCTYPE x [<!ENTITY e SYSTEM \"file:///c:/windows/win.ini\">]><ShowPlanXML>&e;</ShowPlanXML>")]
    public void Anything_but_showplan_xml_is_refused(string text) =>
        Assert.Throws<FormatException>(() => PlanAnalyzer.Analyze(text));
}
