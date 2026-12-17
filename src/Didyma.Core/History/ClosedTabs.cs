using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Didyma.Core.History;

/// <param name="FilePath">The saved file the window showed; "" for an unsaved query.</param>
public sealed record ClosedTab(DateTime ClosedUtc, string FilePath, string Server, string Database, string Text);

/// <summary>
/// The query windows closed last, newest first, kept in a tab-separated file so they survive a
/// restart: a close appends one line, a reopen rewrites the file. Thread-safe.
/// </summary>
public sealed class ClosedTabs
{
    private readonly string _path;
    private readonly int _capacity;
    private readonly object _gate = new();
    private readonly List<ClosedTab> _tabs; // oldest first

    public ClosedTabs(string path, int capacity)
    {
        _path = path;
        _capacity = capacity;
        var lines = File.Exists(path) ? File.ReadAllLines(path, Encoding.UTF8) : Array.Empty<string>();
        var loaded = lines.Select(Parse).Where(t => t is not null).Select(t => t!).ToList();
        _tabs = loaded.Skip(Math.Max(0, loaded.Count - capacity)).ToList();
        if (_tabs.Count != lines.Length) Save();
    }

    /// <summary>Newest first.</summary>
    public IReadOnlyList<ClosedTab> Items
    {
        get
        {
            lock (_gate)
            {
                return Enumerable.Reverse(_tabs).ToList();
            }
        }
    }

    public void Add(ClosedTab tab)
    {
        lock (_gate)
        {
            _tabs.Add(tab);
            if (_tabs.Count > _capacity)
            {
                _tabs.RemoveRange(0, _tabs.Count - _capacity);
                Save();
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.AppendAllText(_path, Serialize(tab) + "\n", new UTF8Encoding(false));
        }
    }

    /// <summary>Removes <paramref name="tab"/> (the newest when null) and returns it; null when there is none.</summary>
    public ClosedTab? Take(ClosedTab? tab = null)
    {
        lock (_gate)
        {
            var index = tab is null ? _tabs.Count - 1 : _tabs.LastIndexOf(tab);
            if (index < 0) return null;
            var taken = _tabs[index];
            _tabs.RemoveAt(index);
            Save();
            return taken;
        }
    }

    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllLines(_path, _tabs.Select(Serialize), new UTF8Encoding(false));
    }

    private static string Serialize(ClosedTab t) => string.Join("\t",
        t.ClosedUtc.ToString("o", CultureInfo.InvariantCulture), QueryHistory.Escape(t.FilePath), QueryHistory.Escape(t.Server), QueryHistory.Escape(t.Database), QueryHistory.Escape(t.Text));

    /// <summary>Null for a line that is not a closed tab (a torn last line, a hand edit).</summary>
    private static ClosedTab? Parse(string line)
    {
        var parts = line.Split('\t');
        if (parts.Length != 5 || !DateTime.TryParse(parts[0], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var closed)) return null;
        return new ClosedTab(closed.ToUniversalTime(), QueryHistory.Unescape(parts[1]), QueryHistory.Unescape(parts[2]), QueryHistory.Unescape(parts[3]), QueryHistory.Unescape(parts[4]));
    }
}
