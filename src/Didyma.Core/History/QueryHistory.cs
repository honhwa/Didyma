using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Didyma.Core.History;

/// <summary>How a run ended; Unknown until SSMS reports the end (or when it never does).</summary>
public enum RunStatus
{
    Unknown,
    Succeeded,
    Failed,
    Cancelled,
}

/// <param name="Id">Ties the run's result, which arrives later, to its entry.</param>
/// <param name="Source">The query window's document name, such as SQLQuery2.sql.</param>
/// <param name="CpuMs">The run's server CPU, from Query Insights; null when it was not measured.</param>
/// <param name="LogicalReads">The run's logical reads, from Query Insights; null when they were not measured.</param>
public sealed record HistoryEntry(DateTime StartedUtc, string Server, string Database, string Login, string Text,
    string Id = "", RunStatus Status = RunStatus.Unknown, long? DurationMs = null, string Source = "", long? CpuMs = null, long? LogicalReads = null)
{
    /// <summary>The query's size in bytes, as UTF-8.</summary>
    public int Size => Encoding.UTF8.GetByteCount(Text);

    /// <summary>SSMS's result for a run (Success, Failure, Cancel, Halted, or several joined) as a status.</summary>
    public static RunStatus StatusOf(string result) =>
        Has(result, "Cancel") ? RunStatus.Cancelled
        : Has(result, "Failure") || Has(result, "Halted") || Has(result, "Timeout") ? RunStatus.Failed
        : Has(result, "Success") ? RunStatus.Succeeded
        : RunStatus.Unknown;

    private static bool Has(string text, string word) => text.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0;
}

/// <summary>
/// Every query run, newest first, kept in one tab-separated file: one entry per line, a run's
/// result appended later as a short "~" line and its cost as a "$" line, so a crash loses at
/// most the line being written. Versions before 1.1 skip "$" lines, so the file stays theirs
/// to read. Loaded once, searched in memory, trimmed to the retention on load. Thread-safe.
/// </summary>
public sealed class QueryHistory
{
    private const string ResultMark = "~";
    private const string CostMark = "$";

    private readonly string _path;
    private readonly object _gate = new();
    private readonly List<HistoryEntry> _entries; // oldest first
    private IReadOnlyDictionary<string, string>? _outliers;

    public QueryHistory(string path, TimeSpan retention, int maxEntries, DateTime? nowUtc = null)
    {
        _path = path;
        var cutoff = (nowUtc ?? DateTime.UtcNow) - retention;
        var lines = File.Exists(path) ? File.ReadAllLines(path, Encoding.UTF8) : Array.Empty<string>();

        var loaded = new List<HistoryEntry>();
        var byId = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            if (line.StartsWith(ResultMark + "\t", StringComparison.Ordinal) || line.StartsWith(CostMark + "\t", StringComparison.Ordinal))
            {
                // A run's result or cost: applied to its entry.
                var parts = line.Split('\t');
                if (parts.Length != 4 || !byId.TryGetValue(parts[1], out var index)) continue;
                if (parts[0] == ResultMark && Enum.TryParse(parts[2], out RunStatus status) && Long(parts[3]) is { } ms)
                {
                    loaded[index] = loaded[index] with { Status = status, DurationMs = ms };
                }
                else if (parts[0] == CostMark && Long(parts[2]) is { } cpu && Long(parts[3]) is { } reads)
                {
                    loaded[index] = loaded[index] with { CpuMs = cpu, LogicalReads = reads };
                }

                continue;
            }

            if (Parse(line) is not { } entry) continue;
            if (entry.Id.Length > 0) byId[entry.Id] = loaded.Count;
            loaded.Add(entry);
        }

        var kept = loaded.Where(e => e.StartedUtc >= cutoff).ToList();
        _entries = kept.Skip(Math.Max(0, kept.Count - maxEntries)).ToList();
        var folded = _entries.SelectMany(Lines).ToList();
        if (folded.Count != lines.Length && File.Exists(path))
        {
            // Results folded in, old entries and torn lines dropped.
            File.WriteAllLines(path, folded, new UTF8Encoding(false));
        }
    }

    public event EventHandler? Changed;

    public int Count
    {
        get { lock (_gate) return _entries.Count; }
    }

    /// <summary>Adds the entry, giving it an id if it has none; returns the entry as stored.</summary>
    public HistoryEntry Add(HistoryEntry entry)
    {
        if (entry.Id.Length == 0) entry = entry with { Id = Guid.NewGuid().ToString("N").Substring(0, 12) };
        lock (_gate)
        {
            _entries.Add(entry);
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.AppendAllText(_path, Serialize(entry) + "\n", new UTF8Encoding(false));
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return entry;
    }

    /// <summary>Records how the run of entry <paramref name="id"/> ended.</summary>
    public void Complete(string id, RunStatus status, TimeSpan duration)
    {
        var ms = (long)Math.Max(0, duration.TotalMilliseconds);
        lock (_gate)
        {
            var index = _entries.FindLastIndex(e => e.Id == id);
            if (index < 0) return;
            _entries[index] = _entries[index] with { Status = status, DurationMs = ms };
            File.AppendAllText(_path, string.Join("\t", ResultMark, id, status.ToString(), ms.ToString(CultureInfo.InvariantCulture)) + "\n", new UTF8Encoding(false));
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Records the server CPU and logical reads of the run of entry <paramref name="id"/>.</summary>
    public void RecordCost(string id, long cpuMs, long logicalReads)
    {
        lock (_gate)
        {
            var index = _entries.FindLastIndex(e => e.Id == id);
            if (index < 0) return;
            _entries[index] = _entries[index] with { CpuMs = cpuMs, LogicalReads = logicalReads };
            _outliers = null;
            File.AppendAllText(_path, CostLine(_entries[index]) + "\n", new UTF8Encoding(false));
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The runs far above the median cost of the earlier runs of the same query (see <see cref="CostOutliers"/>), by id, with why.</summary>
    public IReadOnlyDictionary<string, string> Outliers()
    {
        lock (_gate)
        {
            return _outliers ??= CostOutliers.Find(_entries);
        }
    }

    /// <summary>Forgets every entry and deletes the file.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
            _outliers = null;
            if (File.Exists(_path)) File.Delete(_path);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Newest first, at most <paramref name="max"/>, started at or after <paramref name="sinceUtc"/>.
    /// Every whitespace-separated term must appear in the text, server, database, login or source.
    /// </summary>
    public IReadOnlyList<HistoryEntry> Search(string? terms, int max, DateTime? sinceUtc = null)
    {
        var words = (terms ?? "").Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        lock (_gate)
        {
            var found = new List<HistoryEntry>();
            for (var i = _entries.Count - 1; i >= 0 && found.Count < max; i--)
            {
                var e = _entries[i];
                if (sinceUtc is { } since && e.StartedUtc < since) break; // oldest first, so nothing earlier matches either
                if (words.All(w => Contains(e.Text, w) || Contains(e.Server, w) || Contains(e.Database, w) || Contains(e.Login, w) || Contains(e.Source, w)))
                {
                    found.Add(e);
                }
            }

            return found;
        }
    }

    /// <summary>The entries as CSV with a header, times in local time, ready for Excel.</summary>
    public static string ToCsv(IEnumerable<HistoryEntry> entries)
    {
        static string Field(string value) => value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
        var sb = new StringBuilder("Status,Query Text,Size (Bytes),Executed On,Duration,Source,Server,User,Database\r\n");
        foreach (var e in entries)
        {
            sb.Append(string.Join(",",
                e.Status.ToString(),
                Field(e.Text),
                e.Size.ToString(CultureInfo.InvariantCulture),
                e.StartedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                FormatDuration(e.DurationMs),
                Field(e.Source),
                Field(e.Server),
                Field(e.Login),
                Field(e.Database))).Append("\r\n");
        }

        return sb.ToString();
    }

    /// <summary>00:00:01.234, or empty when the run's end was not seen.</summary>
    public static string FormatDuration(long? ms) =>
        ms is { } value ? TimeSpan.FromMilliseconds(value).ToString(@"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture) : "";

    private static bool Contains(string haystack, string needle) => haystack.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;

    public static string Serialize(HistoryEntry e) => string.Join("\t",
        e.StartedUtc.ToString("o", CultureInfo.InvariantCulture), Escape(e.Server), Escape(e.Database), Escape(e.Login), Escape(e.Text),
        e.Id, e.Status.ToString(), e.DurationMs?.ToString(CultureInfo.InvariantCulture) ?? "", Escape(e.Source));

    /// <summary>The "$" line with the run's cost: its own line, so the entry line keeps the nine fields older versions read.</summary>
    internal static string CostLine(HistoryEntry e) => string.Join("\t", CostMark, e.Id,
        (e.CpuMs ?? 0).ToString(CultureInfo.InvariantCulture), (e.LogicalReads ?? 0).ToString(CultureInfo.InvariantCulture));

    private static IEnumerable<string> Lines(HistoryEntry e)
    {
        yield return Serialize(e);
        if (e.CpuMs is not null && e.Id.Length > 0) yield return CostLine(e);
    }

    private static long? Long(string text) => long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

    /// <summary>Null for a line that is not an entry (a torn last line, a hand edit). Lines written before runs had a result have five fields.</summary>
    public static HistoryEntry? Parse(string line)
    {
        var parts = line.Split('\t');
        if ((parts.Length != 5 && parts.Length != 9) ||
            !DateTime.TryParse(parts[0], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var started))
        {
            return null;
        }

        var entry = new HistoryEntry(started.ToUniversalTime(), Unescape(parts[1]), Unescape(parts[2]), Unescape(parts[3]), Unescape(parts[4]));
        if (parts.Length == 5) return entry;
        return entry with
        {
            Id = parts[5],
            Status = Enum.TryParse(parts[6], out RunStatus status) ? status : RunStatus.Unknown,
            DurationMs = long.TryParse(parts[7], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms) ? ms : null,
            Source = Unescape(parts[8]),
        };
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
