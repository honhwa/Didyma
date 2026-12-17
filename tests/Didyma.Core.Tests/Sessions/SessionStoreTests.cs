using System;
using System.IO;
using System.Linq;
using Didyma.Core.Sessions;
using Xunit;

namespace Didyma.Core.Tests.Sessions;

public sealed class SessionStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "didyma-sessions-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTime Start = new(2026, 12, 17, 9, 0, 0, DateTimeKind.Utc);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static SessionWindow Window(string id, bool hasCopy = true, string file = "") =>
        new(id, id + ".sql", file, "srv-test-01", "Sales", hasCopy);

    /// <summary>A session that ran and ended (its lock released), with <paramref name="windows"/> saved.</summary>
    private Session Ended(SessionStore store, int minutes, params SessionWindow[] windows)
    {
        using var session = store.Begin(Start.AddMinutes(minutes));
        foreach (var w in windows.Where(w => w.HasCopy)) session.SaveText(w.Id, "select " + w.Id);
        session.SaveWindows(windows);
        return session;
    }

    [Fact]
    public void Windows_and_their_text_survive_a_reload()
    {
        var store = new SessionStore(_root, 5);
        using var session = store.Begin(Start);
        var report = Window("w2", hasCopy: true, file: @"C:\Scripts\report.sql") with { Caption = "report.sql\t*" };
        session.SaveText("w1", "select 1\r\n\tfrom dbo.Orders");
        session.SaveText("w2", "select 2");
        session.SaveWindows(new[] { Window("w1"), report, Window("w3", hasCopy: false, file: @"C:\Scripts\clean.sql") });

        var windows = session.Windows();
        Assert.Equal(new[] { Window("w1"), report, Window("w3", hasCopy: false, file: @"C:\Scripts\clean.sql") }, windows);
        Assert.Equal("select 1\r\n\tfrom dbo.Orders", session.Text(windows[0]));
        Assert.Equal("select 2", session.Text(windows[1]));
        Assert.Null(session.Text(windows[2]));
    }

    [Fact]
    public void Copies_go_when_their_window_closes_or_no_longer_needs_one()
    {
        var store = new SessionStore(_root, 5);
        using var session = store.Begin(Start);
        session.SaveText("w1", "a");
        session.SaveText("w2", "b");
        session.SaveWindows(new[] { Window("w1"), Window("w2") });

        session.SaveWindows(new[] { Window("w2", hasCopy: false, file: @"C:\Scripts\b.sql") });

        Assert.Empty(Directory.GetFiles(session.Folder, "*.sql"));
        Assert.Equal(new[] { "w2" }, session.Windows().Select(w => w.Id));
    }

    [Fact]
    public void Torn_lines_and_unsafe_ids_are_dropped()
    {
        var store = new SessionStore(_root, 5);
        using var session = store.Begin(Start);
        File.WriteAllText(Path.Combine(session.Folder, "windows.tsv"),
            "w1\t1\tSQLQuery1.sql\t\tsrv\tdb\n../x\t1\tc\t\ts\td\nw2\t2\tc\t\ts\td\nw3\t1\tcaption");

        Assert.Equal(new[] { "w1" }, session.Windows().Select(w => w.Id));
    }

    [Fact]
    public void Previous_is_the_newest_ended_session_with_windows()
    {
        var store = new SessionStore(_root, 10);
        Ended(store, 1, Window("old"));
        Ended(store, 2, Window("last"));
        Ended(store, 3);
        using var running = store.Begin(Start.AddMinutes(4));
        running.SaveText("busy", "select 1");
        running.SaveWindows(new[] { Window("busy") });
        using var current = store.Begin(Start.AddMinutes(5));

        var previous = store.Previous(current)!;

        Assert.Equal(new[] { "last" }, previous.Windows().Select(w => w.Id));
        Assert.False(previous.Closed);
        previous.MarkClosed();
        Assert.True(store.Previous(current)!.Closed);
    }

    [Fact]
    public void There_is_no_previous_session_at_first()
    {
        var store = new SessionStore(_root, 5);
        using var current = store.Begin(Start);
        Assert.Null(store.Previous(current));
    }

    [Fact]
    public void Begin_keeps_the_newest_and_never_a_running_session()
    {
        var store = new SessionStore(_root, 3);
        using var running = store.Begin(Start);
        for (var i = 1; i <= 5; i++) Ended(store, i, Window("w" + i));
        using var current = store.Begin(Start.AddMinutes(10));

        var left = Directory.GetDirectories(_root).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToList();
        Assert.Equal(4, left.Count);
        Assert.Contains(Path.GetFileName(running.Folder), left);
        Assert.Contains(Path.GetFileName(current.Folder), left);
        Assert.Equal(new[] { "w5" }, store.Previous(current)!.Windows().Select(w => w.Id));
    }
}
