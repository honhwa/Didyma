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
}
