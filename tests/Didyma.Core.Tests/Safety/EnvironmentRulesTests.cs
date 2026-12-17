using Didyma.Core.Safety;
using Xunit;

namespace Didyma.Core.Tests.Safety;

public class EnvironmentRulesTests
{
    private const string Rules = "srv-prod-01/Sandbox*=Sandbox; *prod*=Production;\n*-test*=test ; localhost=Development";

    [Theory]
    [InlineData("srv-prod-01", "Sales", ServerEnvironment.Production)]
    [InlineData("SRV-PROD-01,1433", null, ServerEnvironment.Production)]
    [InlineData("srv-prod-01", "SandboxSales", ServerEnvironment.Sandbox)]
    [InlineData("srv-qa-01", "Sales", null)]
    [InlineData("srv-01-test", "Sales", ServerEnvironment.Test)]
    [InlineData("localhost", "Sales", ServerEnvironment.Development)]
    [InlineData("localhost2", "Sales", null)]
    public void First_matching_rule_wins(string server, string? database, ServerEnvironment? expected)
    {
        Assert.Equal(expected, EnvironmentRules.Match(Rules, server, database));
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("*=Staging; =Production; *=; *=1; srv?=Unknown")]
    public void Broken_or_empty_rules_match_nothing(string? rules)
    {
        Assert.Null(EnvironmentRules.Match(rules, "srv1", "Sales"));
    }

    [Fact]
    public void Question_mark_matches_one_character()
    {
        Assert.Equal(ServerEnvironment.Test, EnvironmentRules.Match("srv-t??=Test", "srv-t01", null));
        Assert.Null(EnvironmentRules.Match("srv-t??=Test", "srv-t1", null));
    }
}
