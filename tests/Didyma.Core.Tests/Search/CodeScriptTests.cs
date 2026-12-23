using System;
using System.Linq;
using Didyma.Core.Search;
using Xunit;

namespace Didyma.Core.Tests.Search;

public class CodeScriptTests
{
    private static CodeObject Object(CodeKind kind, string name, string? parent = null, string? definition = null, string schema = "ops") =>
        new(1, "AeroOps", schema, name, kind, parent, definition, default);

    [Fact]
    public void A_module_is_its_own_code() =>
        Assert.Equal("CREATE VIEW ops.Late AS SELECT 1 AS x", CodeScript.Create(Object(CodeKind.View, "Late", null, "CREATE VIEW ops.Late AS SELECT 1 AS x")));

    [Fact]
    public void Constraints_and_computed_columns_are_the_alter_that_adds_them()
    {
        Assert.Equal("ALTER TABLE ops.FlightLeg\n    ADD CONSTRAINT CK_Leg CHECK ([DelayMinutes]>=(0));",
            CodeScript.Create(Object(CodeKind.CheckConstraint, "CK_Leg", "FlightLeg", "([DelayMinutes]>=(0))")));
        Assert.Equal("ALTER TABLE ops.FlightLeg\n    ADD CONSTRAINT DF_Leg DEFAULT ((0)) FOR DelayMinutes;",
            CodeScript.Create(Object(CodeKind.DefaultConstraint, "DF_Leg", "FlightLeg.DelayMinutes", "((0))")));
        Assert.Equal("ALTER TABLE ops.FlightLeg\n    ADD Pair AS ([OriginCode]+[DestinationCode]);",
            CodeScript.Create(Object(CodeKind.ComputedColumn, "Pair", "FlightLeg", "([OriginCode]+[DestinationCode])")));
    }

    [Fact]
    public void A_job_name_with_a_line_break_stays_inside_the_comment() =>
        Assert.Equal("-- SQL Agent job: Nightly DROP TABLE x\n-- Step: Load\nEXEC ops.usp_Load;",
            CodeScript.Create(Object(CodeKind.JobStep, "Load", "Nightly\nDROP TABLE x", "EXEC ops.usp_Load;", "")));

    [Fact]
    public void Without_code_there_is_no_script()
    {
        Assert.Null(CodeScript.Create(Object(CodeKind.Procedure, "usp_Hidden")));
        Assert.Null(CodeScript.Create(Object(CodeKind.Table, "FlightLeg")));
    }

    [Theory]
    [InlineData(CodeKind.Column, "ops.FlightLeg", "FlightLeg")]
    [InlineData(CodeKind.Column, "ops.Flight.Leg", "Flight.Leg")]
    [InlineData(CodeKind.DefaultConstraint, "FlightLeg.DelayMinutes", "FlightLeg")]
    [InlineData(CodeKind.CheckConstraint, "FlightLeg", "FlightLeg")]
    [InlineData(CodeKind.Procedure, null, "")]
    public void The_table_comes_from_the_parent(CodeKind kind, string? parent, string table) => Assert.Equal(table, CodeScript.TableOf(Object(kind, "X", parent)));

    [Fact]
    public void Object_explorer_finds_a_column_at_its_table()
    {
        Assert.Equal("Server[@Name='SRV']/Database[@Name='AeroOps']/Table[@Name='FlightLeg' and @Schema='ops']", CodeScript.Urn("SRV", Object(CodeKind.Column, "LegId", "ops.FlightLeg")));
        Assert.Equal("Server[@Name='SRV']/Database[@Name='AeroOps']/StoredProcedure[@Name='usp_O''Hare' and @Schema='ops']", CodeScript.Urn("SRV", Object(CodeKind.Procedure, "usp_O'Hare")));
        Assert.Null(CodeScript.Urn("SRV", Object(CodeKind.Trigger, "tr_Leg")));
        Assert.Null(CodeScript.Urn("SRV", Object(CodeKind.JobStep, "Load", "Nightly", "EXEC x")));
    }

    [Fact]
    public void Words_name_kinds()
    {
        Assert.Equal(new[] { CodeKind.Procedure }, CodeKinds.Named("Procedure"));
        Assert.Equal(new[] { CodeKind.CheckConstraint, CodeKind.DefaultConstraint }, CodeKinds.Named("constraint"));
        Assert.Equal(new[] { CodeKind.Column, CodeKind.ComputedColumn }, CodeKinds.Named(" column "));
        Assert.Null(CodeKinds.Named(null));
        Assert.Null(CodeKinds.Named(""));
        Assert.Null(CodeKinds.Named("1"));
        Assert.Null(CodeKinds.Named("spaceship"));
    }

    [Fact]
    public void Every_kind_is_in_one_group() =>
        Assert.Equal(Enum.GetValues(typeof(CodeKind)).Cast<CodeKind>(), CodeKinds.Groups.SelectMany(g => g.Kinds).OrderBy(k => k));
}
