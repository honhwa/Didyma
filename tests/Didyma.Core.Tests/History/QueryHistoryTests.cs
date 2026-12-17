using System;
using System.IO;
using System.Linq;
using Didyma.Core.History;
using Xunit;

namespace Didyma.Core.Tests.History;

public sealed class QueryHistoryTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "didyma-history-" + Guid.NewGuid().ToString("N"), "history.tsv");
    private static readonly DateTime Now = new(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);

    public void Dispose()
    {
        var dir = Path.GetDirectoryName(_path)!;
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    private static HistoryEntry Entry(string text, int minutesAgo = 0, string server = "srv1", string db = "XYEcomStoreFront") =>
        new(Now.AddMinutes(-minutesAgo), server, db, @"CONTOSO\user", text);

    [Fact]
    public void Text_with_tabs_newlines_and_backslashes_round_trips()
    {
        var entry = Entry("select 'a\tb'\r\nfrom [x\\y]\n-- \\n literal");
        Assert.Equal(entry, QueryHistory.Parse(QueryHistory.Serialize(entry)));
        Assert.DoesNotContain("\n", QueryHistory.Serialize(entry));
    }

    [Fact]
    public void Entries_survive_a_reload_newest_first()
    {
        var history = new QueryHistory(_path, TimeSpan.FromDays(60), 1000, Now);
        history.Add(Entry("select 1", 2));
        history.Add(Entry("select 2", 1));

        var reloaded = new QueryHistory(_path, TimeSpan.FromDays(60), 1000, Now);
        Assert.Equal(new[] { "select 2", "select 1" }, reloaded.Search(null, 10).Select(e => e.Text));
    }

    [Fact]
    public void Search_needs_every_term_in_text_server_or_database()
    {
        var history = new QueryHistory(_path, TimeSpan.FromDays(60), 1000, Now);
        history.Add(Entry("select * from dbo.Product", 3));
        history.Add(Entry("select * from dbo.Color", 2, db: "Shop"));
        history.Add(Entry("update dbo.Product set x = 1", 1));

        Assert.Equal(new[] { "update dbo.Product set x = 1", "select * from dbo.Product" }, history.Search("product", 10).Select(e => e.Text));
        Assert.Equal(new[] { "select * from dbo.Color" }, history.Search("SELECT shop", 10).Select(e => e.Text));
        Assert.Single(history.Search(null, 1));
    }

    [Fact]
    public void Load_drops_old_entries_torn_lines_and_the_overflow()
    {
        var history = new QueryHistory(_path, TimeSpan.FromDays(365), 1000, Now);
        history.Add(Entry("too old", 60 * 24 * 100));
        history.Add(Entry("a", 3));
        history.Add(Entry("b", 2));
        history.Add(Entry("c", 1));
        File.AppendAllText(_path, "2026-12-17T11:59:00.0000000Z\tsrv\ttorn");

        var trimmed = new QueryHistory(_path, TimeSpan.FromDays(60), 2, Now);

        Assert.Equal(new[] { "c", "b" }, trimmed.Search(null, 10).Select(e => e.Text));
        Assert.Equal(2, File.ReadAllLines(_path).Length);
    }
    [Fact]
    public void A_run_result_arrives_later_and_survives_a_reload()
    {
        var history = new QueryHistory(_path, TimeSpan.FromDays(60), 1000, Now);
        var added = history.Add(Entry("select 1", 1) with { Source = "SQLQuery2.sql" });
        Assert.NotEqual("", added.Id);
        history.Complete(added.Id, RunStatus.Failed, TimeSpan.FromMilliseconds(1234));

        var reloaded = new QueryHistory(_path, TimeSpan.FromDays(60), 1000, Now);
        var entry = Assert.Single(reloaded.Search(null, 10));
        Assert.Equal((RunStatus.Failed, 1234L, "SQLQuery2.sql"), (entry.Status, entry.DurationMs!.Value, entry.Source));
        Assert.Equal("00:00:01.234", QueryHistory.FormatDuration(entry.DurationMs));
        Assert.Single(File.ReadAllLines(_path)); // the result line was folded into its entry
    }

    [Fact]
    public void Lines_written_before_results_existed_still_load()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllText(_path, "2026-12-17T11:00:00.0000000Z\tsrv1\tSales\tCONTOSO\\user\tselect 1\n");
        var entry = Assert.Single(new QueryHistory(_path, TimeSpan.FromDays(60), 1000, Now).Search(null, 10));
        Assert.Equal(("select 1", RunStatus.Unknown, (long?)null), (entry.Text, entry.Status, entry.DurationMs));
    }

    [Fact]
    public void Period_search_clear_and_csv()
    {
        var history = new QueryHistory(_path, TimeSpan.FromDays(60), 1000, Now);
        history.Add(Entry("select 'old'", 60 * 24 * 10));
        history.Add(Entry("select \"new\", 2", 5) with { Source = "SQLQuery1.sql" });

        var recent = history.Search(null, 10, Now.AddDays(-7));
        Assert.Equal(new[] { "select \"new\", 2" }, recent.Select(e => e.Text));

        var csv = QueryHistory.ToCsv(recent);
        Assert.StartsWith("Status,Query Text,Size (Bytes),Executed On,Duration,Source,Server,User,Database\r\n", csv);
        Assert.Contains("Unknown,\"select \"\"new\"\", 2\",15,", csv);
        Assert.Contains(",SQLQuery1.sql,srv1,CONTOSO\\user,XYEcomStoreFront\r\n", csv);

        history.Clear();
        Assert.Equal(0, history.Count);
        Assert.False(File.Exists(_path));
    }

    [Fact]
    public void A_run_cost_arrives_after_its_result_and_survives_a_reload_on_a_line_of_its_own()
    {
        var history = new QueryHistory(_path, TimeSpan.FromDays(60), 1000, Now);
        var added = history.Add(Entry("select * from ops.FlightLeg", 1));
        history.Complete(added.Id, RunStatus.Succeeded, TimeSpan.FromMilliseconds(2140));
        history.RecordCost(added.Id, 840, 45210);

        var reloaded = new QueryHistory(_path, TimeSpan.FromDays(60), 1000, Now);
        var entry = Assert.Single(reloaded.Search(null, 10));
        Assert.Equal((RunStatus.Succeeded, 2140L, 840L, 45210L), (entry.Status, entry.DurationMs!.Value, entry.CpuMs!.Value, entry.LogicalReads!.Value));

        // Folded: the entry keeps the nine fields older versions read, the cost follows as a "$" line they skip.
        var lines = File.ReadAllLines(_path);
        Assert.Equal(2, lines.Length);
        Assert.Equal(9, lines[0].Split('\t').Length);
        Assert.Equal($"${'\t'}{added.Id}\t840\t45210", lines[1]);
        Assert.Null(QueryHistory.Parse(lines[1]));
        var written = File.GetLastWriteTimeUtc(_path);
        _ = new QueryHistory(_path, TimeSpan.FromDays(60), 1000, Now);
        Assert.Equal(written, File.GetLastWriteTimeUtc(_path)); // a folded file is left alone
    }

    [Fact]
    public void A_run_far_above_the_median_of_the_same_query_is_flagged()
    {
        var history = new QueryHistory(_path, TimeSpan.FromDays(60), 1000, Now);
        void Run(string text, int minutesAgo, long cpu, long reads) => history.RecordCost(history.Add(Entry(text, minutesAgo)).Id, cpu, reads);
        Run("select * from crm.Booking", 50, 200, 9000);
        Run("select * from crm.Booking", 40, 220, 10000);
        Run("select * from crm.Booking", 30, 180, 11000);
        Run("select * from crm.Booking", 20, 2400, 10500); // CPU 12x
        Run("select * from crm.Booking", 10, 210, 40000);  // reads 4x
        Run("select 1", 5, 1, 1);
        Run("select 1", 4, 1, 1);
        Run("select 1", 3, 90, 900); // far above, but below the floors

        var outliers = history.Outliers();
        var runs = history.Search("Booking", 10);
        Assert.Equal(2, outliers.Count);
        Assert.Equal("CPU 12x the median of 3 earlier runs", outliers[runs[1].Id]);
        Assert.Equal("reads 4x the median of 4 earlier runs", outliers[runs[0].Id]);
    }

    [Theory]
    [InlineData("Success", RunStatus.Succeeded)]
    [InlineData("Failure", RunStatus.Failed)]
    [InlineData("Success, Failure", RunStatus.Failed)]
    [InlineData("Cancel", RunStatus.Cancelled)]
    [InlineData("", RunStatus.Unknown)]
    public void Ssms_results_map_to_statuses(string result, RunStatus status) => Assert.Equal(status, HistoryEntry.StatusOf(result));
}
