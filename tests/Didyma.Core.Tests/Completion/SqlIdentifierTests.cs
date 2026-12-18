using Didyma.Core.Completion;
using Xunit;

namespace Didyma.Core.Tests.Completion;

public class SqlIdentifierTests
{
    [Theory]
    [InlineData("AeroOps.ops.FlightLeg", new[] { "AeroOps", "ops", "FlightLeg" })]
    [InlineData("AeroOps.ops.Flight Leg", new[] { "AeroOps", "ops", "Flight Leg" })]
    [InlineData("[Aero.Ops].[ops].[Leg]]; DROP TABLE x--]", new[] { "Aero.Ops", "ops", "Leg]; DROP TABLE x--" })]
    [InlineData("\"Aero\"\"Ops\".ops.Leg[1]", new[] { "Aero\"Ops", "ops", "Leg[1]" })]
    [InlineData("AeroOps..FlightLeg", new[] { "AeroOps", "", "FlightLeg" })]
    [InlineData("FlightLeg", new[] { "FlightLeg" })]
    [InlineData("[Aero.Ops", new[] { "Aero.Ops" })]
    [InlineData("", new[] { "" })]
    public void Parts_splits_a_dotted_name_outside_brackets_and_quotes(string name, string[] parts) =>
        Assert.Equal(parts, SqlIdentifier.Parts(name));

    [Theory]
    [InlineData("Flight Leg", "[Flight Leg]")]
    [InlineData("Leg]; DROP TABLE x--", "[Leg]]; DROP TABLE x--]")]
    [InlineData("", "")]
    public void Bracket_quotes_any_name_and_parts_reads_it_back(string name, string bracketed)
    {
        Assert.Equal(bracketed, SqlIdentifier.Bracket(name));
        Assert.Equal(new[] { "Aero.Ops", name }, SqlIdentifier.Parts(SqlIdentifier.Bracket("Aero.Ops") + "." + SqlIdentifier.Bracket(name)));
    }
}
