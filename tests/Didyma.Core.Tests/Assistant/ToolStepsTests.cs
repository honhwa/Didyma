using Didyma.Core.Assistant;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Didyma.Core.Tests.Assistant;

public class ToolStepsTests
{
    [Theory]
    [InlineData("find_objects", """{"text":"flight leg"}""", "Searching for 'flight leg'")]
    [InlineData("describe_table", """{"name":"ops.FlightLeg"}""", "Reading ops.FlightLeg")]
    [InlineData("read_editor", "{}", "Reading the query window")]
    [InlineData("write_sql", """{"sql":"SELECT 1","mode":"insert"}""", "Writing SQL")]
    [InlineData("write_sql", """{"sql":"","mode":"replace_all"}""", "Clearing the query window")]
    [InlineData("run_pending", "{}", "Running…")]
    [InlineData("sample_values", """{"table":"ops.FlightLeg","column":"Origin"}""", "Checking values of Origin")]
    [InlineData("search_code", """{"text":"FlightLeg"}""", "Searching the code for 'FlightLeg'")]
    [InlineData("explain_last_run", "{}", "Reading the run's cost")]
    [InlineData("read_results", """{"max_rows":5}""", "Reading results")]
    public void Running_names_what_the_tool_does(string name, string args, string expected) =>
        Assert.Equal(expected, ToolSteps.Running(name, JObject.Parse(args)));

    [Fact]
    public void Done_says_what_came_of_it()
    {
        var ran = JObject.Parse("""{"run":"ran","outcome":{"succeeded":true,"resultSets":[{"rows":37}]}}""");

        Assert.Equal("37 rows", ToolSteps.Done("run_pending", new JObject(), ran));
        Assert.Equal("Wrote and ran SQL: 37 rows", ToolSteps.Done("write_sql", JObject.Parse("""{"sql":"SELECT 1","mode":"insert","run":true}"""), ran));
        Assert.Equal("Found 2 matches for 'leg'", ToolSteps.Done("find_objects", JObject.Parse("""{"text":"leg"}"""), JObject.Parse("""{"objects":[{},{}]}""")));
        Assert.Equal("Nothing found for 'leg'", ToolSteps.Done("find_objects", JObject.Parse("""{"text":"leg"}"""), JObject.Parse("""{"objects":[]}""")));
        Assert.Equal("Found 'Leg' in the code of 1 object", ToolSteps.Done("search_code", JObject.Parse("""{"text":"Leg"}"""), JObject.Parse("""{"objects":[{}]}""")));
        Assert.Equal("No code you can read uses 'Leg'", ToolSteps.Done("search_code", JObject.Parse("""{"text":"Leg"}"""), JObject.Parse("""{"objects":[]}""")));
        Assert.Equal("Not in the code searched so far: 'Leg'", ToolSteps.Done("search_code", JObject.Parse("""{"text":"Leg"}"""), JObject.Parse("""{"objects":[],"notSearched":["Hangar"]}""")));
        Assert.Equal("Failed", ToolSteps.Done("run_pending", new JObject(), JObject.Parse("""{"run":"ran","outcome":{"succeeded":false}}""")));
    }

    [Fact]
    public void A_failed_tool_keeps_its_running_label() =>
        Assert.Equal("Reading ops.Nothing", ToolSteps.Done("describe_table", JObject.Parse("""{"name":"ops.Nothing"}"""), JObject.Parse("""{"error":"No table"}""")));

    [Fact]
    public void Run_summary_counts_rows_per_result_set()
    {
        Assert.Equal("1 row, 2 rows", ToolSteps.RunSummary(JObject.Parse("""{"succeeded":true,"resultSets":[{"rows":1},{"rows":2}]}""")));
        Assert.Equal("Done; no rows returned", ToolSteps.RunSummary(JObject.Parse("""{"succeeded":true,"resultSets":[]}""")));
        Assert.Equal("Still running after 60 seconds", ToolSteps.RunSummary(null));
    }
}
