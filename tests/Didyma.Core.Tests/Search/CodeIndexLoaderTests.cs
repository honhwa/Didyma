using System;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Didyma.Core.Catalog;
using Didyma.Core.Search;
using Xunit;

namespace Didyma.Core.Tests.Search;

public class CodeIndexLoaderTests
{
    private static readonly DateTime Modified = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Merge_drops_changed_and_removed_ids_adds_fetched_and_keeps_the_rest()
    {
        var kept = new CodeObject(1, "AeroOps", "ops", "GetFlightLegs", CodeKind.Procedure, null, "SELECT 1", Modified);
        var cached = new CodeIndex("AeroOps", new[]
        {
            kept,
            new CodeObject(2, "AeroOps", "crm", "GetBookings", CodeKind.Procedure, null, "old", Modified),
            new CodeObject(3, "AeroOps", "crm", "GetPassengers", CodeKind.Procedure, null, "gone", Modified),
            new CodeObject(5, "AeroOps", "fleet", "GetAircraft", CodeKind.Procedure, null, "dropped meanwhile", Modified),
        }, Modified, CodeIndexSerializer.FormatVersion);
        var fetched = new[]
        {
            new CodeObject(2, "AeroOps", "crm", "GetBookings", CodeKind.Procedure, null, "new", Modified.AddMinutes(1)),
            new CodeObject(4, "AeroOps", "crm", "GetBookingLegs", CodeKind.Procedure, null, "added", Modified),
        };
        var refreshed = Modified.AddHours(1);

        // 2 changed, 5 changed but no longer there to fetch, 3 removed.
        var merged = CodeIndexLoader.Merge(cached, new long[] { 2, 5, 3 }, fetched, refreshed);

        Assert.Equal(new long[] { 1, 2, 4 }, merged.Objects.Select(o => o.ObjectId).OrderBy(id => id));
        Assert.Same(kept, merged.Objects.Single(o => o.ObjectId == 1));
        Assert.Equal("new", merged.Objects.Single(o => o.ObjectId == 2).Definition);
        Assert.Equal("AeroOps", merged.Database);
        Assert.Equal(refreshed, merged.RefreshedUtc);
        Assert.Equal(CodeIndexSerializer.FormatVersion, merged.FormatVersion);
    }

    [Fact]
    public void Merge_never_keeps_two_objects_with_one_id()
    {
        var cached = new CodeIndex("AeroOps", new[] { new CodeObject(7, "AeroOps", "ops", "GetFlightLegs", CodeKind.Procedure, null, "old", Modified) },
            Modified, CodeIndexSerializer.FormatVersion);

        var merged = CodeIndexLoader.Merge(cached, Array.Empty<long>(),
            new[] { new CodeObject(7, "AeroOps", "ops", "GetFlightLegs", CodeKind.Procedure, null, "new", Modified) }, Modified);

        Assert.Equal("new", Assert.Single(merged.Objects).Definition);
    }

    [Fact]
    public void Merge_returns_the_cached_index_itself_when_nothing_was_dropped_or_fetched()
    {
        var cached = new CodeIndex("AeroOps", new[] { new CodeObject(1, "AeroOps", "ops", "GetFlightLegs", CodeKind.Procedure, null, "SELECT 1", Modified) },
            Modified, CodeIndexSerializer.FormatVersion);

        // An id the diff saw but the module read never returns (say, a CLR trigger, or an object dropped in between).
        Assert.Same(cached, CodeIndexLoader.Merge(cached, new long[] { 99 }, Array.Empty<CodeObject>(), Modified.AddHours(1)));
    }

    [Fact]
    public void The_jobs_index_is_kept_while_no_step_is_added_removed_or_modified()
    {
        var job = Guid.NewGuid();
        CodeObject Step(int id, DateTime modified) =>
            new(CodeIndexLoader.JobStepId(job, id), "", "", "Step " + id, CodeKind.JobStep, "Nightly flight legs", "EXEC ops.ArchiveFlightLegs;", modified);

        var first = CodeIndexLoader.JobsIndex(null, new[] { Step(1, Modified), Step(2, Modified) }, Modified);
        Assert.Equal("", first.Database);
        Assert.Equal(2, first.Objects.Count);

        Assert.Same(first, CodeIndexLoader.JobsIndex(first, new[] { Step(2, Modified), Step(1, Modified) }, Modified.AddHours(1)));
        Assert.NotSame(first, CodeIndexLoader.JobsIndex(first, new[] { Step(1, Modified), Step(2, Modified.AddMinutes(1)) }, Modified));
        Assert.NotSame(first, CodeIndexLoader.JobsIndex(first, new[] { Step(1, Modified) }, Modified));
        Assert.NotSame(first, CodeIndexLoader.JobsIndex(first, new[] { Step(1, Modified), Step(2, Modified), Step(3, Modified) }, Modified));
    }

    [Fact]
    public void A_job_step_id_is_stable_negative_and_differs_by_job_and_step()
    {
        var job = new Guid("6f9619ff-8b86-d011-b42d-00c04fc964ff");
        var other = new Guid("0f8fad5b-d9cb-469f-a165-70867728950e");

        Assert.Equal(CodeIndexLoader.JobStepId(job, 1), CodeIndexLoader.JobStepId(job, 1));
        Assert.True(CodeIndexLoader.JobStepId(job, 1) < 0);
        Assert.True(CodeIndexLoader.JobStepId(other, 1) < 0);
        Assert.NotEqual(CodeIndexLoader.JobStepId(job, 1), CodeIndexLoader.JobStepId(job, 2));
        Assert.NotEqual(CodeIndexLoader.JobStepId(job, 1), CodeIndexLoader.JobStepId(other, 1));
    }

    [Fact]
    public async Task Job_rows_become_server_level_job_steps_named_by_step_with_the_job_as_parent()
    {
        var job = Guid.NewGuid();
        var table = new DataTable();
        table.Columns.Add("job_id", typeof(Guid));
        table.Columns.Add("name", typeof(string));
        table.Columns.Add("step_id", typeof(int));
        table.Columns.Add("step_name", typeof(string));
        table.Columns.Add("subsystem", typeof(string));
        table.Columns.Add("command", typeof(string));
        table.Columns.Add("database_name", typeof(string));
        table.Columns.Add("date_modified", typeof(DateTime));
        table.Rows.Add(job, "Nightly flight legs", 1, "Archive legs", "TSQL", "EXEC ops.ArchiveFlightLegs;", "AeroOps", Modified);
        table.Rows.Add(job, "Nightly flight legs", 2, "Notify", "CmdExec", DBNull.Value, DBNull.Value, Modified);

        var steps = await CodeIndexLoader.ReadJobStepsAsync(table.CreateDataReader(), CancellationToken.None);

        Assert.Equal(2, steps.Count);
        var first = steps[0];
        Assert.Equal(CodeIndexLoader.JobStepId(job, 1), first.ObjectId);
        Assert.Equal("", first.Database);
        Assert.Equal("", first.Schema);
        Assert.Equal("Archive legs", first.Name);
        Assert.Equal("Nightly flight legs", first.Parent);
        Assert.Equal(CodeKind.JobStep, first.Kind);
        Assert.Equal("EXEC ops.ArchiveFlightLegs;", first.Definition);
        Assert.Equal(Modified, first.Modified);
        Assert.Null(steps[1].Definition);
        Assert.NotEqual(first.ObjectId, steps[1].ObjectId);
    }

    [Fact]
    public void Name_only_objects_cover_tables_views_routines_and_table_and_view_columns()
    {
        var columns = new[] { new ColumnInfo("LegId", "INT", false, true, true), new ColumnInfo("Origin", "CHAR(3)", false, false, false) };
        var catalog = new DatabaseCatalog("AeroOps", new[]
        {
            new DbObject("ops", "FlightLeg", ObjectKind.Table, columns),
            new DbObject("ops", "OpenFlightLegs", ObjectKind.View, new[] { new ColumnInfo("LegId", "INT", false, false, false) }),
            new DbObject("ops", "GetFlightLegs", ObjectKind.Procedure, Array.Empty<ColumnInfo>()),
            new DbObject("ops", "LegMinutes", ObjectKind.ScalarFunction, Array.Empty<ColumnInfo>()),
            new DbObject("ops", "LegsOf", ObjectKind.TableFunction, new[] { new ColumnInfo("LegId", "INT", false, false, false) }),
            new DbObject("ops", "Legs", ObjectKind.Synonym, Array.Empty<ColumnInfo>()),
        }, Array.Empty<ForeignKey>());

        var objects = CodeIndexLoader.NameOnly("AeroOps", catalog);

        Assert.Equal(new[]
        {
            ("FlightLeg", CodeKind.Table, (string?)null),
            ("LegId", CodeKind.Column, "ops.FlightLeg"),
            ("Origin", CodeKind.Column, "ops.FlightLeg"),
            ("OpenFlightLegs", CodeKind.View, null),
            ("LegId", CodeKind.Column, "ops.OpenFlightLegs"),
            ("GetFlightLegs", CodeKind.Procedure, null),
            ("LegMinutes", CodeKind.Function, null),
            ("LegsOf", CodeKind.Function, null),
        }, objects.Select(o => (o.Name, o.Kind, o.Parent)));
        Assert.All(objects, o =>
        {
            Assert.Equal("AeroOps", o.Database);
            Assert.Equal("ops", o.Schema);
            Assert.Null(o.Definition);
        });
    }
}
