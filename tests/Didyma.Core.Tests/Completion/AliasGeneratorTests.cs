using Didyma.Core.Completion;
using Xunit;

namespace Didyma.Core.Tests.Completion;

public class AliasGeneratorTests
{
    [Theory]
    [InlineData("ProductVariant", "PV")]
    [InlineData("User", "U")]
    [InlineData("user_role", "UR")]
    [InlineData("TBL_X", "TX")]
    [InlineData("XYEcomStoreFront", "XESF")]
    [InlineData("Order2Line", "O2L")]
    [InlineData("#tmp", "T")]
    [InlineData("@rows", "R")]
    public void Takes_upper_case_initials(string name, string alias) =>
        Assert.Equal(alias, AliasGenerator.Create(name, new string[0]));

    [Fact]
    public void Numbers_a_used_alias_from_two()
    {
        Assert.Equal("PV2", AliasGenerator.Create("ProductVariant", new[] { "pv" }));
        Assert.Equal("PV3", AliasGenerator.Create("ProductVariant", new[] { "PV", "PV2" }));
    }

    [Theory]
    [InlineData("OrderNumber", "ON1")]
    [InlineData("IsActive", "IA")]
    [InlineData("Ascii", "A")]
    [InlineData("InputSource", "IS1")]
    public void Numbers_a_reserved_alias_from_one(string name, string alias) =>
        Assert.Equal(alias, AliasGenerator.Create(name, new string[0]));

    [Fact]
    public void Empty_names_fall_back_to_T() => Assert.Equal("T", AliasGenerator.Create("___", new string[0]));
}
