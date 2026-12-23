using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Didyma.Core.Assistant;
using Didyma.Core.Safety;
using Didyma.Core.Search;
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
        Assert.Contains("list_databases", names); // names are level-1 data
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
    public async Task A_ran_action_carries_the_outcome_the_model_was_told()
    {
        var (box, _) = Toolbox(AssistantRunMode.AskEveryTime);
        var actions = new List<AssistantAction>();
        box.ActionTaken += actions.Add;
        await box.InvokeAsync("write_sql", Args(sql: "SELECT * FROM ops.FlightLeg", mode: "insert", run: true), default);
        box.UserTurn();

        var ran = await box.InvokeAsync("run_pending", new JObject(), default);

        Assert.True(JToken.DeepEquals(ran["outcome"], actions.Single(a => a.Kind == "ran").Outcome));
        Assert.All(actions.Where(a => a.Kind != "ran"), a => Assert.Null(a.Outcome));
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
        Assert.Equal(new AssistantAction("refused", "SELECT * FROM ops.FlightLeg", "Not run: the user declined.", "window-1"), actions[0]);
    }

    [Fact]
    public async Task Actions_name_the_window_of_their_statement()
    {
        var (box, host) = Toolbox(AssistantRunMode.AskEveryTime);
        var actions = new List<AssistantAction>();
        box.ActionTaken += actions.Add;
        await box.InvokeAsync("write_sql", Args(sql: "SELECT * FROM ops.FlightLeg", mode: "insert", run: true), default);

        host.Editor = host.Editor! with { WindowId = "window-2" };
        box.UserTurn();
        await box.InvokeAsync("run_pending", new JObject(), default); // refused: the statement waits in window-1

        Assert.Equal(new[] { "written", "pending", "refused" }, actions.Select(a => a.Kind));
        Assert.All(actions, a => Assert.Equal("window-1", a.WindowId));
    }

    [Theory]
    [InlineData("SELECT FlightLegId FROM ops.FlightLeg")]
    [InlineData("SELECT * FROM ops.FlightLeg WHERE Origin = 'IST'")]
    [InlineData("-- SELECT * FROM ops.FlightLeg")]
    [InlineData("SELECT 'SELECT * FROM ops.FlightLeg' AS Note")]
    public async Task Pending_run_refuses_after_the_statement_changed(string text)
    {
        var (box, host) = Toolbox(AssistantRunMode.AskEveryTime);
        await box.InvokeAsync("write_sql", Args(sql: "SELECT * FROM ops.FlightLeg", mode: "insert", run: true), default);
        host.Editor = host.Editor! with { Text = text };
        box.UserTurn();

        var result = await box.InvokeAsync("run_pending", new JObject(), default);

        Assert.Contains("changed", (string)result["error"]!);
        Assert.Empty(host.Runs);
    }

    [Fact]
    public async Task Pending_run_runs_when_the_editor_holds_it_among_other_statements()
    {
        var (box, host) = Toolbox(AssistantRunMode.AskEveryTime);
        const string sql = "-- legs and aircraft\nSELECT * FROM ops.FlightLeg;\nSELECT * FROM fleet.Aircraft\n";
        await box.InvokeAsync("write_sql", Args(sql: sql, mode: "insert", run: true), default);
        host.Editor = host.Editor! with { Text = "SELECT 1;\r\nSELECT * FROM ops.FlightLeg;\r\nSELECT * FROM fleet.Aircraft\r\nGO\r\nSELECT 2" };
        box.UserTurn();

        var result = await box.InvokeAsync("run_pending", new JObject(), default);

        Assert.Equal("ran", (string)result["run"]!);
        Assert.Equal(sql, host.Runs.Single());
    }

    [Fact]
    public async Task Pending_run_refuses_a_confirmation_of_another_statement()
    {
        var (box, host) = Toolbox(AssistantRunMode.AskEveryTime);
        await box.InvokeAsync("write_sql", Args(sql: "SELECT * FROM ops.FlightLeg", mode: "insert", run: true), default);
        box.UserTurn();

        var other = await box.InvokeAsync("run_pending", new JObject { ["sql"] = "SELECT * FROM fleet.Aircraft" }, default);
        Assert.Contains("changed", (string)other["error"]!);
        Assert.Empty(host.Runs);

        var same = await box.InvokeAsync("run_pending", new JObject { ["sql"] = "SELECT * FROM ops.FlightLeg" }, default);
        Assert.Equal("ran", (string)same["run"]!);
    }

    [Fact]
    public async Task A_confirmation_of_another_statement_is_no_reply()
    {
        var (box, host) = Toolbox(AssistantRunMode.AskEveryTime);
        await box.InvokeAsync("write_sql", Args(sql: "SELECT * FROM ops.FlightLeg", mode: "insert", run: true), default);

        Assert.False(box.UserConfirmed("SELECT * FROM fleet.Aircraft"));
        Assert.Contains("no reply", (string)(await box.InvokeAsync("run_pending", new JObject(), default))["error"]!);
        Assert.False(box.UserConfirmed(null));
        Assert.Contains("no reply", (string)(await box.InvokeAsync("run_pending", new JObject(), default))["error"]!);
        Assert.Empty(host.Runs);

        Assert.True(box.UserConfirmed("SELECT * FROM ops.FlightLeg"));
        Assert.Equal("ran", (string)(await box.InvokeAsync("run_pending", new JObject { ["sql"] = "SELECT * FROM ops.FlightLeg" }, default))["run"]!);
    }

    [Fact]
    public async Task A_data_level_lowered_during_a_run_applies_to_its_outcome()
    {
        var host = new FakeHost();
        var options = new AssistantOptions(AssistantDataLevel.Results, AssistantRunMode.AskOnProduction);
        var box = new AssistantToolbox(host, () => options);
        host.RunResult = new RunOutcome(false, 245, 16, "Conversion failed when converting the varchar value 'Jane' to data type int.", Array.Empty<ResultShape>(), AllMessages: "Jane");
        host.OnRun = () => options = options with { Data = AssistantDataLevel.NamesOnly };

        var result = await box.InvokeAsync("write_sql", Args(sql: "SELECT * FROM ops.FlightLeg", mode: "insert", run: true), default);

        Assert.Equal("ran", (string)result["run"]!);
        Assert.DoesNotContain("Jane", result.ToString());
    }

    [Fact]
    public async Task Pending_run_refuses_after_the_run_mode_became_write_only()
    {
        var host = new FakeHost();
        var options = new AssistantOptions(AssistantDataLevel.NamesAndChecks, AssistantRunMode.AskEveryTime);
        var box = new AssistantToolbox(host, () => options);
        await box.InvokeAsync("write_sql", Args(sql: "SELECT * FROM ops.FlightLeg", mode: "insert", run: true), default);
        options = options with { RunMode = AssistantRunMode.WriteOnly };
        box.UserTurn();

        var result = await box.InvokeAsync("run_pending", new JObject(), default);

        Assert.NotNull(result["error"]);
        Assert.Empty(host.Runs);
    }

    [Fact]
    public async Task A_failing_listener_does_not_change_the_result()
    {
        var (box, host) = Toolbox(AssistantRunMode.AskOnProduction);
        box.ActionTaken += _ => throw new InvalidOperationException("listener failed");

        var result = await box.InvokeAsync("write_sql", Args(sql: "SELECT * FROM ops.FlightLeg", mode: "insert", run: true), default);

        Assert.Equal("ran", (string)result["run"]!);
        Assert.Single(host.Runs);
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
    public async Task Ask_on_production_runs_at_once_without_an_environment()
    {
        var (box, host) = Toolbox(AssistantRunMode.AskOnProduction);
        host.Editor = host.Editor! with { Environment = null };

        var result = await box.InvokeAsync("write_sql", Args(sql: "SELECT * FROM ops.FlightLeg", mode: "insert", run: true), default);

        Assert.Equal("ran", (string)result["run"]!);
        Assert.Single(host.Runs);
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
    public async Task Replace_all_writes_the_whole_query_window_and_empty_sql_clears_it()
    {
        var (box, host) = Toolbox(AssistantRunMode.AskEveryTime);
        var actions = new List<AssistantAction>();
        box.ActionTaken += actions.Add;

        var replaced = await box.InvokeAsync("write_sql", Args(sql: "SELECT * FROM ops.FlightLeg", mode: "replace_all", run: false), default);
        var cleared = await box.InvokeAsync("write_sql", Args(sql: "", mode: "replace_all", run: true), default);

        Assert.True((bool)replaced["written"]!);
        Assert.True((bool)cleared["written"]!);
        Assert.Null(cleared["run"]); // nothing to run
        Assert.Equal(new[] { ("SELECT * FROM ops.FlightLeg", WriteMode.ReplaceAll), ("", WriteMode.ReplaceAll) }, host.Writes);
        Assert.Equal("", host.Editor!.Text);
        Assert.Empty(host.Runs);
        Assert.Equal(new[] { "written", "written" }, actions.Select(a => a.Kind));
    }

    [Theory]
    [InlineData("insert")]
    [InlineData("replace_statement")]
    [InlineData("replace_selection")]
    public async Task Only_replace_all_takes_empty_sql(string mode)
    {
        var (box, host) = Toolbox(AssistantRunMode.AskEveryTime);

        var result = await box.InvokeAsync("write_sql", Args(sql: " ", mode: mode, run: false), default);

        Assert.Equal("sql is required", (string)result["error"]!);
        Assert.Empty(host.Writes);
    }

    [Fact]
    public void Write_sql_declares_replace_all_at_every_level()
    {
        var write = new AssistantToolbox(new FakeHost(), () => new AssistantOptions(AssistantDataLevel.NamesOnly, AssistantRunMode.WriteOnly)).Declarations()
            .Single(d => (string)d["name"]! == "write_sql");

        Assert.Contains("replace_all", write["parameters"]!["properties"]!["mode"]!["enum"]!.Select(v => (string)v!));
    }

    [Fact]
    public async Task List_databases_names_every_database_of_the_server_and_the_current_one()
    {
        var (box, _) = Toolbox(AssistantRunMode.WriteOnly, AssistantDataLevel.NamesOnly);

        var result = await box.InvokeAsync("list_databases", new JObject(), default);

        Assert.Equal("AeroOps", (string)result["current"]!);
        Assert.Equal(new[] { "AeroOps", "AeroOpsArchive" }, result["databases"]!.Select(d => (string)d!));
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

        Assert.Equal(("[AeroOps].[ops].[FlightLeg]", "Origin"), host.Samples.Single());
        Assert.Equal("IST", (string)result["values"]![0]!["value"]!);
    }

    [Fact]
    public async Task Sample_values_cuts_long_values_at_two_hundred_characters()
    {
        var (box, host) = Toolbox(AssistantRunMode.AskEveryTime);
        host.SampleResult = new[] { new SampleValue(new string('x', 300), 1), new SampleValue(null, 2) };

        var result = await box.InvokeAsync("sample_values", new JObject { ["table"] = "ops.FlightLeg", ["column"] = "Status" }, default);

        Assert.Equal(new string('x', 200) + "…", (string)result["values"]![0]!["value"]!);
        Assert.Null((string?)result["values"]![1]!["value"]);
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
    public async Task Read_results_after_a_users_run_masks_columns_named_like_any_classified_column()
    {
        var (box, host) = Toolbox(AssistantRunMode.AskEveryTime, AssistantDataLevel.Results);
        host.Editor = host.Editor! with { Text = "" };
        host.Results = new ResultRows(new[] { "Email", "FullName" }, new[] { new string?[] { "jane@example.com", "Jane Doe" } });

        var result = await box.InvokeAsync("read_results", new JObject { ["max_rows"] = 10 }, default);

        Assert.Equal(new[] { "jane@example.com", "(classified)" }, result["rows"]![0]!.Select(v => (string)v!));
    }

    [Fact]
    public async Task Read_results_after_the_assistants_own_run_masks_by_its_tables()
    {
        var (box, host) = Toolbox(AssistantRunMode.AskOnProduction, AssistantDataLevel.Results);
        await box.InvokeAsync("write_sql", Args(sql: "SELECT Origin AS FullName FROM ops.FlightLeg", mode: "insert", run: true), default);
        host.Results = new ResultRows(new[] { "FullName" }, new[] { new string?[] { "IST" } });

        var own = await box.InvokeAsync("read_results", new JObject { ["max_rows"] = 10 }, default);
        host.Editor = host.Editor! with { LastRunByAssistant = false }; // the user ran something since
        var users = await box.InvokeAsync("read_results", new JObject { ["max_rows"] = 10 }, default);

        Assert.Equal("IST", (string)own["rows"]![0]![0]!);
        Assert.Equal("(classified)", (string)users["rows"]![0]![0]!);
    }

    [Theory]
    [InlineData("SELECT * FROM Unknown.dbo.X")]
    [InlineData("SELECT * FROM NotLoaded")]
    public async Task Read_results_masks_everything_when_a_table_is_unknown(string text)
    {
        var (box, host) = Toolbox(AssistantRunMode.AskEveryTime, AssistantDataLevel.Results);
        host.Editor = host.Editor! with { Text = text };
        host.Results = new ResultRows(new[] { "Origin", "Gate" }, new[] { new string?[] { "IST", "A1" } });

        var result = await box.InvokeAsync("read_results", new JObject { ["max_rows"] = 10 }, default);

        Assert.Equal(new[] { "(classified)", "(classified)" }, result["rows"]![0]!.Select(v => (string)v!));
    }

    [Fact]
    public async Task Read_results_keeps_values_of_ctes_temp_tables_and_known_tables()
    {
        var (box, host) = Toolbox(AssistantRunMode.AskEveryTime, AssistantDataLevel.Results);
        host.Editor = host.Editor! with { Text = "WITH L AS (SELECT Origin FROM FlightLeg) SELECT * FROM L JOIN #Gates G ON 1 = 1 JOIN @Seen S ON 1 = 1 JOIN sys.objects O ON 1 = 1" };
        host.Results = new ResultRows(new[] { "Origin" }, new[] { new string?[] { "IST" } });

        var result = await box.InvokeAsync("read_results", new JObject { ["max_rows"] = 10 }, default);

        Assert.Equal("IST", (string)result["rows"]![0]![0]!);
    }

    [Fact]
    public async Task Read_results_takes_at_most_fifty_rows()
    {
        var (box, host) = Toolbox(AssistantRunMode.AskEveryTime, AssistantDataLevel.Results);
        host.Editor = host.Editor! with { Text = "SELECT Origin FROM ops.FlightLeg" };
        host.Results = new ResultRows(new[] { "Origin" }, Enumerable.Range(0, 80).Select(i => (IReadOnlyList<string?>)new string?[] { "IST" + i }).ToList());

        var result = await box.InvokeAsync("read_results", new JObject { ["max_rows"] = 500 }, default);

        Assert.Equal(50, host.RowsAsked);
        Assert.Equal(50, result["rows"]!.Count());
    }

    [Fact]
    public async Task Read_results_needs_a_connection()
    {
        var (box, host) = Toolbox(AssistantRunMode.AskEveryTime, AssistantDataLevel.Results);
        host.Editor = host.Editor! with { Server = null };
        host.Results = new ResultRows(new[] { "Origin" }, new[] { new string?[] { "IST" } });

        var result = await box.InvokeAsync("read_results", new JObject { ["max_rows"] = 10 }, default);

        Assert.Equal("The query window is not connected", (string)result["error"]!);
        Assert.Null(host.RowsAsked);
    }

    [Theory]
    [InlineData(AssistantDataLevel.NamesAndChecks, "Conversion failed when converting the varchar value '…' to data type int.")]
    [InlineData(AssistantDataLevel.Results, "Conversion failed when converting the varchar value 'Jane' to data type int.")]
    public async Task Host_errors_are_masked_below_level_three(AssistantDataLevel level, string expected)
    {
        var (box, host) = Toolbox(AssistantRunMode.AskEveryTime, level);
        host.SampleError = new InvalidOperationException("Conversion failed when converting the varchar value 'Jane' to data type int.");

        var result = await box.InvokeAsync("sample_values", new JObject { ["table"] = "ops.FlightLeg", ["column"] = "Origin" }, default);

        Assert.Equal(expected, (string)result["error"]!);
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
    [InlineData(AssistantDataLevel.NamesAndChecks, "Last run: 0.2 s · CPU 40 ms\n- Parameter sniffing: @Origin = '…'")]
    [InlineData(AssistantDataLevel.Results, "Last run: 0.2 s · CPU 40 ms\n- Parameter sniffing: @Origin = 'IST' but ran with 'SAW'")]
    public async Task Explain_last_run_masks_plan_findings_below_level_three(AssistantDataLevel level, string expected)
    {
        var (box, host) = Toolbox(AssistantRunMode.AskEveryTime, level);
        host.Insights = "Last run: 0.2 s · CPU 40 ms\n- Parameter sniffing: @Origin = 'IST' but ran with 'SAW'";

        var result = await box.InvokeAsync("explain_last_run", new JObject(), default);

        Assert.Equal(expected, (string)result["summary"]!);
    }

    [Theory]
    [InlineData("SELECT * FROM ops.FlightLeg FL JOIN [crm].[Booking] B ON 1 = 1 CROSS APPLY (SELECT * FROM AeroOpsArchive..FlightLeg) A, fleet.Aircraft",
                "ops.FlightLeg|[crm].[Booking]|fleet.Aircraft|AeroOpsArchive..FlightLeg")]
    [InlineData("WITH L AS (SELECT FlightLegId FROM ops.FlightLeg) SELECT * FROM L", "ops.FlightLeg|L")]
    public void Statement_tables_are_named_as_written(string sql, string expected) =>
        Assert.Equal(expected, string.Join("|", StatementTables.Referenced(sql)));

    [Theory]
    [InlineData(AssistantDataLevel.NamesOnly, false)]
    [InlineData(AssistantDataLevel.NamesAndChecks, true)]
    [InlineData(AssistantDataLevel.Results, true)]
    public void Search_code_needs_more_than_the_names_level(AssistantDataLevel level, bool declared) =>
        Assert.Equal(declared, Names(new AssistantOptions(level, AssistantRunMode.AskEveryTime)).Contains("search_code"));

    [Fact]
    public async Task Search_code_names_what_uses_a_table_with_the_line()
    {
        var (box, host) = Toolbox(AssistantRunMode.AskEveryTime);
        host.Code.Add(Procedure("usp_CancelLeg", "CREATE PROCEDURE ops.usp_CancelLeg AS\r\n    UPDATE ops.FlightLeg SET Status = 'Cancelled';"));
        host.Code.Add(Procedure("usp_CrewForLeg", "CREATE PROCEDURE ops.usp_CrewForLeg AS SELECT * FROM crew.FlightLegCrew;"));
        host.Unread = new[] { "Hangar" };

        var result = await box.InvokeAsync("search_code", new JObject { ["text"] = "FlightLeg", ["kind"] = "procedure" }, default);

        var hit = Assert.Single(result["objects"]!);
        Assert.Equal("AeroOps.ops.usp_CancelLeg", (string)hit["name"]!);
        Assert.Equal("procedure", (string)hit["kind"]!);
        Assert.Equal(2, (int)hit["line"]!);
        Assert.Equal("UPDATE ops.FlightLeg SET Status = '…';", (string)hit["code"]!);
        Assert.Equal("Hangar", (string)result["notSearched"]![0]!);
        Assert.Equal(new[] { CodeKind.Procedure }, Assert.Single(host.CodeQueries).Kinds);
    }

    [Fact]
    public async Task Search_code_finds_part_of_a_word_when_the_word_itself_is_nowhere()
    {
        var (box, host) = Toolbox(AssistantRunMode.AskEveryTime);
        host.Code.Add(Procedure("usp_CrewForLeg", "CREATE PROCEDURE ops.usp_CrewForLeg AS SELECT * FROM crew.FlightLegCrew;"));

        var result = await box.InvokeAsync("search_code", new JObject { ["text"] = "LegCrew" }, default);

        Assert.Single(result["objects"]!);
    }

    [Theory]
    [InlineData("SELECT 1 -- Leg of 'Jane Doe'", "SELECT 1 -- Leg of '…'")]
    [InlineData("SET @x = N'Jane Doe' + Leg", "SET @x = N'…' + Leg")]
    [InlineData("SET @x = \"Jane Doe\" + Leg", "SET @x = '…' + Leg")]
    [InlineData("SET @x = '\r\nJane Doe Leg' + Leg", "+ Leg")]
    [InlineData("SELECT Leg /* 'Jane\r\nDoe' */", "SELECT Leg /* '…'")]
    [InlineData("SELECT Leg -- don't show 'Jane Doe'", "SELECT Leg -- don'…'")]
    [InlineData("/* isn't 'Jane\r\nDoe' Leg */ SELECT Leg", "SELECT Leg")]
    public async Task Search_code_masks_literals_below_the_results_level(string code, string expected)
    {
        var (box, host) = Toolbox(AssistantRunMode.AskEveryTime);
        host.Code.Add(Procedure("p", code));

        var result = await box.InvokeAsync("search_code", new JObject { ["text"] = "Leg" }, default);

        Assert.Equal(expected, (string)result["objects"]![0]!["code"]!);
        Assert.DoesNotContain("Jane", result.ToString());

        (box, host) = Toolbox(AssistantRunMode.AskEveryTime, AssistantDataLevel.Results);
        host.Code.Add(Procedure("p", "SET @x = 'Jane Doe' + Leg"));
        Assert.Contains("Jane Doe", (await box.InvokeAsync("search_code", new JObject { ["text"] = "Leg" }, default)).ToString());
    }

    [Theory]
    [InlineData(AssistantDataLevel.NamesAndChecks)]
    [InlineData(AssistantDataLevel.Results)]
    public async Task Search_code_never_shows_the_text_of_a_job_step(AssistantDataLevel level)
    {
        var (box, host) = Toolbox(AssistantRunMode.AskEveryTime, level);
        host.Code.Add(new CodeObject(-1, "AeroOps", "", "Export", CodeKind.JobStep, "Nightly", "bcp ops.FlightLeg out legs.csv -U loader -P Secret123", default));

        var result = await box.InvokeAsync("search_code", new JObject { ["text"] = "FlightLeg" }, default);

        Assert.Equal("SQL Agent job Nightly, step Export", (string)Assert.Single(result["objects"]!)["name"]!);
        Assert.DoesNotContain("Secret123", result.ToString());
    }

    [Fact]
    public async Task Search_code_shows_twenty_objects_and_says_how_many_more()
    {
        var (box, host) = Toolbox(AssistantRunMode.AskEveryTime);
        for (var i = 0; i < 23; i++) host.Code.Add(Procedure("usp_" + i, "SELECT * FROM ops.FlightLeg WHERE Note = 1" + new string('0', 400)));

        var result = await box.InvokeAsync("search_code", new JObject { ["text"] = "FlightLeg" }, default);

        Assert.Equal(20, result["objects"]!.Count());
        Assert.Equal(3, (int)result["more"]!);
        Assert.Equal(201, ((string)result["objects"]![0]!["code"]!).Length);
    }

    private static CodeObject Procedure(string name, string code) => new(name.GetHashCode(), "AeroOps", "ops", name, CodeKind.Procedure, null, code, default);

    private static (AssistantToolbox Box, FakeHost Host) Toolbox(AssistantRunMode runMode, AssistantDataLevel level = AssistantDataLevel.NamesAndChecks)
    {
        var host = new FakeHost();
        return (new AssistantToolbox(host, () => new AssistantOptions(level, runMode)), host);
    }

    private static List<string> Names(AssistantOptions options) =>
        new AssistantToolbox(new FakeHost(), () => options).Declarations().Select(d => (string)d["name"]!).ToList();

    private static JObject Args(string sql, string mode, bool run) => new() { ["sql"] = sql, ["mode"] = mode, ["run"] = run };
}
