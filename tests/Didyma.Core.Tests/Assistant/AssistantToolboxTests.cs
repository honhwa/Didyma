using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Didyma.Core.Assistant;
using Didyma.Core.Safety;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Didyma.Core.Tests.Assistant;

public class AssistantToolboxTests
{
    [Fact]
    public void Declarations_follow_level_and_run_mode()
    {
        var names = Names(new AssistantOptions(AssistantDataLevel.NamesOnly, AssistantRunMode.WriteOnly));
        Assert.DoesNotContain("sample_values", names); Assert.DoesNotContain("read_results", names); Assert.DoesNotContain("run_pending", names);
        Assert.Contains("read_results", Names(new AssistantOptions(AssistantDataLevel.Results, AssistantRunMode.AskEveryTime)));

        var writeOnly = new AssistantToolbox(new FakeHost(), () => new AssistantOptions(AssistantDataLevel.NamesOnly, AssistantRunMode.WriteOnly)).Declarations();
        Assert.Null(writeOnly.Single(d => (string)d["name"]! == "write_sql")["parameters"]!["properties"]!["run"]);
    }

    [Fact]
    public async Task A_tool_above_the_data_level_is_refused_even_if_called()
    {
        var (box, host) = Toolbox(AssistantRunMode.AskEveryTime, AssistantDataLevel.NamesAndChecks);
        host.Results = new ResultRows(new[] { "Origin" }, new[] { new string?[] { "IST" } });

        var result = await box.InvokeAsync("read_results", new JObject { ["max_rows"] = 5 }, default);

        Assert.NotNull(result["error"]);
        Assert.DoesNotContain("IST", result.ToString());
    }

    [Fact]
    public async Task Ask_every_time_makes_a_pending_run_and_runs_only_after_a_user_turn()
    {
        var (box, host) = Toolbox(AssistantRunMode.AskEveryTime);
        var w = await box.InvokeAsync("write_sql", Args(sql: "SELECT * FROM ops.FlightLeg", mode: "insert", run: true), default);
        Assert.Equal("confirm", (string)w["run"]!);
        Assert.Empty(host.Runs);
        Assert.Contains("no reply", (string)(await box.InvokeAsync("run_pending", new JObject(), default))["error"]!);
        box.UserTurn();
        await box.InvokeAsync("run_pending", new JObject(), default);
        Assert.Single(host.Runs);
    }

    [Fact]
    public async Task A_pending_run_runs_once()
    {
        var (box, host) = Toolbox(AssistantRunMode.AskEveryTime);
        await box.InvokeAsync("write_sql", Args(sql: "SELECT * FROM ops.FlightLeg", mode: "insert", run: true), default);
        box.UserTurn();

        var ran = await box.InvokeAsync("run_pending", new JObject(), default);
        var again = await box.InvokeAsync("run_pending", new JObject(), default);

        Assert.Equal("ran", (string)ran["run"]!);
        Assert.Equal(2, (long)ran["outcome"]!["resultSets"]![0]!["rows"]!);
        Assert.Contains("nothing to run", (string)again["error"]!);
        Assert.Single(host.Runs);
    }

    [Fact]
    public async Task Cancel_pending_clears_the_run()
    {
        var (box, host) = Toolbox(AssistantRunMode.AskEveryTime);
        var actions = new List<AssistantAction>();
        await box.InvokeAsync("write_sql", Args(sql: "SELECT * FROM ops.FlightLeg", mode: "insert", run: true), default);
        box.ActionTaken += actions.Add;

        box.CancelPending();
        box.UserTurn();
        var result = await box.InvokeAsync("run_pending", new JObject(), default);

        Assert.Contains("nothing to run", (string)result["error"]!);
        Assert.Empty(host.Runs);
        Assert.Equal(new AssistantAction("refused", "SELECT * FROM ops.FlightLeg", "Not run: the user declined."), actions[0]);
    }

    [Fact]
    public async Task Pending_run_refuses_after_the_statement_changed()
    {
        var (box, host) = Toolbox(AssistantRunMode.AskEveryTime);
        await box.InvokeAsync("write_sql", Args(sql: "SELECT * FROM ops.FlightLeg", mode: "insert", run: true), default);
        host.Editor = host.Editor! with { Text = "SELECT FlightLegId FROM ops.FlightLeg" };
        box.UserTurn();

        var result = await box.InvokeAsync("run_pending", new JObject(), default);

        Assert.Contains("changed", (string)result["error"]!);
        Assert.Empty(host.Runs);
    }

    [Fact]
    public async Task Pending_run_refuses_in_another_window()
    {
        var (box, host) = Toolbox(AssistantRunMode.AskEveryTime);
        await box.InvokeAsync("write_sql", Args(sql: "SELECT * FROM ops.FlightLeg", mode: "insert", run: true), default);
        host.Editor = host.Editor! with { WindowId = "window-2" };
        box.UserTurn();

        var result = await box.InvokeAsync("run_pending", new JObject(), default);

        Assert.Contains("another query window", (string)result["error"]!);
        Assert.Empty(host.Runs);
    }

    [Fact]
    public async Task Ask_on_production_runs_at_once_elsewhere()
    {
        var (box, host) = Toolbox(AssistantRunMode.AskOnProduction);
        host.Editor = host.Editor! with { Environment = ServerEnvironment.Development };

        var result = await box.InvokeAsync("write_sql", Args(sql: "SELECT * FROM ops.FlightLeg", mode: "insert", run: true), default);

        Assert.Single(host.Runs);
        Assert.Equal("ran", (string)result["run"]!);
    }

    [Fact]
    public async Task Ask_on_production_asks_on_production()
    {
        var (box, host) = Toolbox(AssistantRunMode.AskOnProduction);
        host.Editor = host.Editor! with { Environment = ServerEnvironment.Production };

        var result = await box.InvokeAsync("write_sql", Args(sql: "SELECT * FROM ops.FlightLeg", mode: "insert", run: true), default);

        Assert.Equal("confirm", (string)result["run"]!);
        Assert.NotNull(result["ask"]);
        Assert.Empty(host.Runs);
    }

    [Fact]
    public async Task Data_changing_sql_is_written_and_never_run()
    {
        var (box, host) = Toolbox(AssistantRunMode.AskOnProduction);
        var actions = new List<AssistantAction>();
        box.ActionTaken += actions.Add;

        var result = await box.InvokeAsync("write_sql", Args(sql: "DELETE FROM ops.FlightLeg WHERE FlightLegId = 7", mode: "insert", run: true), default);
        box.UserTurn();
        var pending = await box.InvokeAsync("run_pending", new JObject(), default);

        Assert.Equal("not-run", (string)result["run"]!);
        Assert.Single(host.Writes);
        Assert.Empty(host.Runs);
        Assert.Contains("nothing to run", (string)pending["error"]!);
        Assert.Equal(new[] { "written", "not-run", "refused" }, actions.Select(a => a.Kind));
    }

    [Fact]
    public async Task Write_only_never_runs()
    {
        var (box, host) = Toolbox(AssistantRunMode.WriteOnly);

        var result = await box.InvokeAsync("write_sql", Args(sql: "SELECT * FROM ops.FlightLeg", mode: "insert", run: true), default);

        Assert.Single(host.Writes);
        Assert.Empty(host.Runs);
        Assert.Null(result["run"]);
    }

    [Fact]
    public async Task No_query_window_is_an_error_not_an_exception()
    {
        var (box, host) = Toolbox(AssistantRunMode.AskEveryTime, AssistantDataLevel.Results);
        host.Editor = null;
        var args = new JObject { ["text"] = "FL", ["name"] = "ops.FlightLeg", ["sql"] = "SELECT 1", ["mode"] = "insert", ["run"] = true, ["table"] = "ops.FlightLeg", ["column"] = "Origin", ["max_rows"] = 5 };

        foreach (var name in box.Declarations().Select(d => (string)d["name"]!))
        {
            Assert.Equal("No query window is open", (string)(await box.InvokeAsync(name, args, default))["error"]!);
        }

        Assert.Empty(host.Writes);
    }

    [Fact]
    public async Task A_window_without_a_connection_is_an_error()
    {
        var (box, host) = Toolbox(AssistantRunMode.AskEveryTime);
        host.Editor = host.Editor! with { Server = null, Database = null };

        Assert.Equal("The query window is not connected", (string)(await box.InvokeAsync("find_objects", new JObject { ["text"] = "FL" }, default))["error"]!);
    }

    [Fact]
    public async Task Find_objects_and_describe_table_read_the_catalogs()
    {
        var (box, _) = Toolbox(AssistantRunMode.AskEveryTime);

        var found = await box.InvokeAsync("find_objects", new JObject { ["text"] = "flight leg", ["kind"] = "table" }, default);
        var described = await box.InvokeAsync("describe_table", new JObject { ["name"] = "AeroOpsArchive.ops.[FlightLeg]" }, default);

        Assert.Equal("AeroOps.ops.FlightLeg", (string)found["objects"]![0]!["name"]!);
        Assert.Equal("AeroOpsArchive.ops.FlightLeg", (string)described["name"]!);
        Assert.Contains("No table", (string)(await box.InvokeAsync("describe_table", new JObject { ["name"] = "ops.Nothing" }, default))["error"]!);
    }

    [Fact]
    public async Task Sample_values_refuses_a_classified_column()
    {
        var (box, host) = Toolbox(AssistantRunMode.AskEveryTime);

        var result = await box.InvokeAsync("sample_values", new JObject { ["table"] = "crm.Passenger", ["column"] = "FullName" }, default);

        Assert.Contains("classified", (string)result["error"]!);
        Assert.Empty(host.Samples);
    }

    [Fact]
    public async Task Sample_values_asks_the_host_with_the_resolved_names()
    {
        var (box, host) = Toolbox(AssistantRunMode.AskEveryTime);

        var result = await box.InvokeAsync("sample_values", new JObject { ["table"] = "FlightLeg", ["column"] = "origin" }, default);

        Assert.Equal(("AeroOps.ops.FlightLeg", "Origin"), host.Samples.Single());
        Assert.Equal("IST", (string)result["values"]![0]!["value"]!);
    }

    [Fact]
    public async Task Read_results_masks_classified_columns()
    {
        var (box, host) = Toolbox(AssistantRunMode.AskEveryTime, AssistantDataLevel.Results);
        host.Editor = host.Editor! with { Text = "SELECT P.FullName, P.Email FROM crm.Passenger P" };
        host.Results = new ResultRows(new[] { "FullName", "Email" }, new[] { new string?[] { "Jane Doe", "jane@example.com" } });

        var result = await box.InvokeAsync("read_results", new JObject { ["max_rows"] = 10 }, default);

        Assert.Equal("(classified)", (string)result["rows"]![0]![0]!);
        Assert.Equal("jane@example.com", (string)result["rows"]![0]![1]!);
        Assert.DoesNotContain("Jane Doe", result.ToString());
    }

    [Fact]
    public async Task Read_results_masks_against_the_assistants_own_run_too()
    {
        var (box, host) = Toolbox(AssistantRunMode.AskOnProduction, AssistantDataLevel.Results);
        await box.InvokeAsync("write_sql", Args(sql: "SELECT FullName FROM crm.Passenger", mode: "insert", run: true), default);
        host.Editor = host.Editor! with { Text = "" };
        host.Results = new ResultRows(new[] { "FullName" }, new[] { new string?[] { "Jane Doe" } });

        var result = await box.InvokeAsync("read_results", new JObject { ["max_rows"] = 10 }, default);

        Assert.Equal("(classified)", (string)result["rows"]![0]![0]!);
    }

    [Fact]
    public async Task Read_editor_truncates_long_text()
    {
        var (box, host) = Toolbox(AssistantRunMode.AskEveryTime);
        host.Editor = host.Editor! with { Text = new string('x', 300_000) };

        var result = await box.InvokeAsync("read_editor", new JObject(), default);

        Assert.Equal(20_000, ((string)result["text"]!).Length);
        Assert.True((bool)result["truncated"]!);
    }

    [Fact]
    public async Task Explain_last_run_returns_the_summary_or_an_error()
    {
        var (box, host) = Toolbox(AssistantRunMode.AskEveryTime);

        Assert.NotNull((await box.InvokeAsync("explain_last_run", new JObject(), default))["error"]);
        host.Insights = "0.2 s, 1,204 reads";
        Assert.Equal("0.2 s, 1,204 reads", (string)(await box.InvokeAsync("explain_last_run", new JObject(), default))["summary"]!);
    }

    [Theory]
    [InlineData("SELECT * FROM ops.FlightLeg FL JOIN [crm].[Booking] B ON 1 = 1 CROSS APPLY (SELECT * FROM AeroOpsArchive..FlightLeg) A, fleet.Aircraft",
                "ops.FlightLeg|[crm].[Booking]|fleet.Aircraft|AeroOpsArchive..FlightLeg")]
    [InlineData("WITH L AS (SELECT FlightLegId FROM ops.FlightLeg) SELECT * FROM L", "ops.FlightLeg|L")]
    public void Statement_tables_are_named_as_written(string sql, string expected) =>
        Assert.Equal(expected, string.Join("|", StatementTables.Referenced(sql)));

    private static (AssistantToolbox Box, FakeHost Host) Toolbox(AssistantRunMode runMode, AssistantDataLevel level = AssistantDataLevel.NamesAndChecks)
    {
        var host = new FakeHost();
        return (new AssistantToolbox(host, () => new AssistantOptions(level, runMode)), host);
    }

    private static List<string> Names(AssistantOptions options) =>
        new AssistantToolbox(new FakeHost(), () => options).Declarations().Select(d => (string)d["name"]!).ToList();

    private static JObject Args(string sql, string mode, bool run) => new() { ["sql"] = sql, ["mode"] = mode, ["run"] = run };
}
