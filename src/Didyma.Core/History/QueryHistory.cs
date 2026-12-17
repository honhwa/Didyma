using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Didyma.Core.History;

public sealed record HistoryEntry(DateTime StartedUtc, string Server, string Database, string Login, string Text);

/// <summary>
/// Every query run, newest first, kept in one tab-separated file (one entry per line, so a crash
/// can lose at most the line being written). Loaded once, searched in memory, trimmed to the
/// retention on load. Thread-safe.
/// </summary>
public sealed class QueryHistory
{
    private readonly string _path;
    private readonly object _gate = new();
    private readonly List<HistoryEntry> _entries; // oldest first

    public QueryHistory(string path, TimeSpan retention, int maxEntries, DateTime? nowUtc = null)
    {
        _path = path;
        var cutoff = (nowUtc ?? DateTime.UtcNow) - retention;
        var lines = File.Exists(path) ? File.ReadAllLines(path, Encoding.UTF8) : Array.Empty<string>();
        var loaded = lines.Select(Parse).Where(e => e is not null).Select(e => e!).ToList();
        _entries = loaded.Where(e => e.StartedUtc >= cutoff).Skip(Math.Max(0, loaded.Count(e => e.StartedUtc >= cutoff) - maxEntries)).ToList();
        if (_entries.Count != lines.Length && File.Exists(path))
        {
            File.WriteAllLines(path, _entries.Select(Serialize), new UTF8Encoding(false));
        }
    }

    public event EventHandler? Changed;

    public int Count
    {
        get { lock (_gate) return _entries.Count; }
    }

    public void Add(HistoryEntry entry)
    {
        lock (_gate)
        {
            _entries.Add(entry);
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.AppendAllText(_path, Serialize(entry) + "\n", new UTF8Encoding(false));
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Newest first. Every whitespace-separated term must appear in the text, server or database.</summary>
    public IReadOnlyList<HistoryEntry> Search(string? terms, int max)
    {
        var words = (terms ?? "").Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        lock (_gate)
        {
            var found = new List<HistoryEntry>();
            for (var i = _entries.Count - 1; i >= 0 && found.Count < max; i--)
            {
                var e = _entries[i];
                if (words.All(w => Contains(e.Text, w) || Contains(e.Server, w) || Contains(e.Database, w)))
                {
                    found.Add(e);
                }
            }

            return found;
        }
    }

    private static bool Contains(string haystack, string needle) => haystack.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;

    public static string Serialize(HistoryEntry e) => string.Join("\t",
        e.StartedUtc.ToString("o", CultureInfo.InvariantCulture), Escape(e.Server), Escape(e.Database), Escape(e.Login), Escape(e.Text));

    /// <summary>Null for a line that is not an entry (a torn last line, a hand edit).</summary>
    public static HistoryEntry? Parse(string line)
    {
        var parts = line.Split('\t');
        if (parts.Length != 5 ||
            !DateTime.TryParse(parts[0], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var started))
        {
            return null;
        }

        return new HistoryEntry(started.ToUniversalTime(), Unescape(parts[1]), Unescape(parts[2]), Unescape(parts[3]), Unescape(parts[4]));
    }

    internal static string Escape(string value) =>
        value.Replace("\\", "\\\\").Replace("\t", "\\t").Replace("\r", "\\r").Replace("\n", "\\n");

    internal static string Unescape(string value)
    {
        var sb = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\' && i + 1 < value.Length)
            {
                i++;
                sb.Append(value[i] switch { 't' => '\t', 'r' => '\r', 'n' => '\n', _ => value[i] });
            }
            else
            {
                sb.Append(value[i]);
            }
        }

        return sb.ToString();
    }
}
