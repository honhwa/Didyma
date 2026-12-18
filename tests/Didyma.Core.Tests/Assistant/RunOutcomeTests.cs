using System;
using Didyma.Core.Assistant;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Didyma.Core.Tests.Assistant;

public class RunOutcomeTests
{
    [Theory]
    [InlineData("Violation of PRIMARY KEY constraint 'PK_Booking'. Cannot insert duplicate key in object 'crm.Booking'. The duplicate key value is (12345).",
                "Violation of PRIMARY KEY constraint '…'. The duplicate key value is (…).")]
    [InlineData("Conversion failed when converting the varchar value 'Jane Doe' to data type int.",
                "Conversion failed when converting the varchar value '…' to data type int.")]
    [InlineData("Conversion failed when converting the varchar value 'O'Brien' to data type int.", "…")]
    [InlineData("The booking isn't valid because column 'EndDate' is null.", "…")]
    [InlineData("O'Brien\nMsg 207, Level 16, State 1, Line 2\nInvalid column name 'Foo'.",
                "…\nMsg 207, Level 16, State 1, Line 2\nInvalid column name '…'.")]
    [InlineData("Invalid column name 'Gat'.", "Invalid column name '…'.")]
    [InlineData("Invalid object name \"Gat\".", "Invalid object name \"…\".")]
    [InlineData("Could not find [Gat] here.", "Could not find […] here.")]
    [InlineData("Row with RowGuid 3fa85f64-5717-4562-b3fc-2c963f66afa6 not found", "Row with RowGuid … not found")]
    [InlineData("value 3.14159 on 2026-12-18 at 10.0.0.1", "value … on … at …")]
    [InlineData("Msg 208, Level 16, State 1, Line 3", "Msg 208, Level 16, State 1, Line 3")]
    [InlineData("value 'Jane", "…")]
    public void Mask_removes_literals(string message, string masked) => Assert.Equal(masked, RunOutcome.Mask(message));

    [Fact]
    public void Level_one_reports_only_success_and_masked_error()
    {
        var o = new RunOutcome(false, 245, 16, "Conversion failed when converting the varchar value 'Jane' to data type int.", new[] { new ResultShape(3, new[] { "A" }) });
        var j = o.ToJson(AssistantDataLevel.NamesOnly);
        Assert.False((bool)j["succeeded"]!);
        Assert.Equal(245, (int)j["error"]!["number"]!);
        Assert.DoesNotContain("Jane", j.ToString());
        Assert.Null(j["resultSets"]);
    }

    [Fact]
    public void Level_two_adds_shapes_level_three_the_full_message()
    {
        var o = new RunOutcome(true, null, null, "(37 rows affected)", new[] { new ResultShape(37, new[] { "FlightLegId", "Origin" }) });
        Assert.Equal(37, (long)o.ToJson(AssistantDataLevel.NamesAndChecks)["resultSets"]![0]!["rows"]!);
        Assert.Contains("37 rows", o.ToJson(AssistantDataLevel.Results)["message"]!.ToString());
    }

    [Fact]
    public void High_numbered_errors_withhold_their_message_below_level_three()
    {
        var o = new RunOutcome(false, 50001, 16, "RAISERROR: refund amount '250.00' exceeds limit.", Array.Empty<ResultShape>());

        var level1 = o.ToJson(AssistantDataLevel.NamesOnly);
        Assert.True((bool)level1["error"]!["messageWithheld"]!);
        Assert.Null(level1["error"]!["message"]);

        var level2 = o.ToJson(AssistantDataLevel.NamesAndChecks);
        Assert.True((bool)level2["error"]!["messageWithheld"]!);
        Assert.Null(level2["error"]!["message"]);

        var level3 = o.ToJson(AssistantDataLevel.Results);
        Assert.Null(level3["error"]!["messageWithheld"]);
        Assert.Equal("RAISERROR: refund amount '250.00' exceeds limit.", (string)level3["error"]!["message"]!);
    }

    [Fact]
    public void Level_three_message_prefers_all_messages_over_the_error_text()
    {
        var o = new RunOutcome(true, null, null, null, new[] { new ResultShape(37, new[] { "FlightLegId" }) }, AllMessages: "(37 rows affected)\nDone.");

        Assert.Equal("(37 rows affected)\nDone.", (string)o.ToJson(AssistantDataLevel.Results)["message"]!);
        Assert.Null(o.ToJson(AssistantDataLevel.NamesAndChecks)["message"]);
    }
}
