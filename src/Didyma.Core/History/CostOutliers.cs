using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Didyma.Core.History;

/// <summary>
/// Finds runs whose CPU or logical reads are far above the median of the earlier runs of the
/// same query text: at least <see cref="Factor"/> times, over at least
/// <see cref="MinEarlierRuns"/> earlier runs, and above a floor so tiny queries do not count.
/// </summary>
public static class CostOutliers
{
    public const double Factor = 3;
    public const int MinEarlierRuns = 2;

    /// <summary>The median is taken over at most this many of the latest earlier runs.</summary>
    public const int Window = 20;

    public const long MinCpuMs = 100;
    public const long MinReads = 1_000;

    /// <summary>The flagged runs by id, each with why: "CPU 12x the median of 5 earlier runs".</summary>
    public static IReadOnlyDictionary<string, string> Find(IEnumerable<HistoryEntry> entries)
    {
        var flagged = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var runs in entries.Where(e => e.CpuMs is not null && e.LogicalReads is not null && e.Id.Length > 0)
                     .GroupBy(e => e.Text, StringComparer.Ordinal))
        {
            var ordered = runs.OrderBy(e => e.StartedUtc).ToList();
            for (var i = MinEarlierRuns; i < ordered.Count; i++)
            {
                var first = Math.Max(0, i - Window);
                var earlier = ordered.GetRange(first, i - first);
                var run = ordered[i];
                var cpu = Times(run.CpuMs!.Value, Median(earlier.Select(e => e.CpuMs!.Value)), MinCpuMs);
                var reads = Times(run.LogicalReads!.Value, Median(earlier.Select(e => e.LogicalReads!.Value)), MinReads);
                if (cpu is null && reads is null) continue;
                var what = string.Join(" and ", new[] { cpu is { } c ? $"CPU {c}x" : null, reads is { } r ? $"reads {r}x" : null }.Where(s => s is not null));
                flagged[run.Id] = $"{what} the median of {earlier.Count} earlier runs";
            }
        }

        return flagged;
    }

    /// <summary>How many times the median, rounded, when it is far above it; null otherwise.</summary>
    private static string? Times(long value, double median, long floor) =>
        value >= floor && value >= Factor * Math.Max(median, 1) ? (value / Math.Max(median, 1)).ToString("0", CultureInfo.InvariantCulture) : null;

    private static double Median(IEnumerable<long> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        return sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2.0;
    }
}
