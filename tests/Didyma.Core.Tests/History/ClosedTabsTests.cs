using System;
using System.IO;
using System.Linq;
using Didyma.Core.History;
using Xunit;

namespace Didyma.Core.Tests.History;

public sealed class ClosedTabsTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "didyma-closed-" + Guid.NewGuid().ToString("N"), "closed-tabs.tsv");
    private static readonly DateTime Now = new(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);

    public void Dispose()
    {
        var dir = Path.GetDirectoryName(_path)!;
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    private static ClosedTab Tab(string text, string file = "") => new(Now, file, "srv-prod-01", "Sales", text);

    [Fact]
    public void Survive_a_reload_newest_first_with_multiline_text()
    {
        var tabs = new ClosedTabs(_path, 10);
        tabs.Add(Tab("select 1\r\n\tfrom dbo.Orders"));
        tabs.Add(Tab("select 2", @"C:\Scripts\report.sql"));

        var reloaded = new ClosedTabs(_path, 10);
        Assert.Equal(new[] { Tab("select 2", @"C:\Scripts\report.sql"), Tab("select 1\r\n\tfrom dbo.Orders") }, reloaded.Items);
    }

    [Fact]
    public void Take_removes_the_newest_or_the_one_asked_for()
    {
        var tabs = new ClosedTabs(_path, 10);
        tabs.Add(Tab("a"));
        tabs.Add(Tab("b"));
        tabs.Add(Tab("c"));

        Assert.Equal("c", tabs.Take()!.Text);
        Assert.Equal("a", tabs.Take(Tab("a"))!.Text);
        Assert.Null(tabs.Take(Tab("missing")));
        Assert.Equal(new[] { "b" }, new ClosedTabs(_path, 10).Items.Select(t => t.Text));
        Assert.Equal("b", tabs.Take()!.Text);
        Assert.Null(tabs.Take());
    }

    [Fact]
    public void Keeps_only_the_newest_up_to_capacity()
    {
        var tabs = new ClosedTabs(_path, 2);
        foreach (var text in new[] { "a", "b", "c" }) tabs.Add(Tab(text));

        Assert.Equal(new[] { "c", "b" }, tabs.Items.Select(t => t.Text));
        Assert.Equal(new[] { "c", "b" }, new ClosedTabs(_path, 2).Items.Select(t => t.Text));
        Assert.Equal(new[] { "c" }, new ClosedTabs(_path, 1).Items.Select(t => t.Text));
    }

    [Fact]
    public void Torn_lines_are_dropped()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllText(_path, "not a tab\n2026-12-17T12:00:00.0000000Z\t\tsrv\tdb\tselect 1\n2026-12-17T12:00");
        Assert.Equal(new[] { "select 1" }, new ClosedTabs(_path, 10).Items.Select(t => t.Text));
    }
}
