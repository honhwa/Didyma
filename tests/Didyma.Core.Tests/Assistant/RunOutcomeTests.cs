using Didyma.Core.Assistant;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Didyma.Core.Tests.Assistant;

public class RunOutcomeTests
{
    [Theory]
    [InlineData("Conversion failed when converting the varchar value 'Jane Doe' to data type int.",
                "Conversion failed when converting the varchar value '…' to data type int.")]
    [InlineData("Violation of PRIMARY KEY constraint 'PK_Booking'. Cannot insert duplicate key in object 'crm.Booking'. The duplicate key value is (12345).",
                "Violation of PRIMARY KEY constraint '…'. Cannot insert duplicate key in object '…'. The duplicate key value is (…).")]
    [InlineData("Invalid column name 'Gat'.", "Invalid column name '…'.")]
    [InlineData("Msg 208, Level 16, State 1, Line 3", "Msg 208, Level 16, State 1, Line 3")]
    [InlineData("value 'Jane", "value '…")]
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
}
