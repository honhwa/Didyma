using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Didyma.Core.Insights;

/// <summary>
/// What one run of a query window cost: the difference between its session's counters
/// before and after the run. The counters are null when they could not be read; <see cref="Note"/> says why.
/// </summary>
/// <param name="Rows">The rows SSMS counted (returned or affected); null when unknown.</param>
/// <param name="Waits">The run's waits, longest first.</param>
public sealed record RunCost(TimeSpan Elapsed, long? Rows, long? CpuMs, long? LogicalReads, long? PhysicalReads, long? Writes,
    IReadOnlyList<KeyValuePair<string, long>> Waits, string? Note = null)
{
    /// <summary>Memory allocations SQL Server counts as waits on every query: nothing the run waited for.</summary>
    private static readonly HashSet<string> Benign = new(StringComparer.Ordinal) { "MEMORY_ALLOCATION_EXT", "RESERVED_MEMORY_ALLOCATION_EXT" };

    /// <summary>A page is 8 KB.</summary>
    public double? LogicalReadsMb => LogicalReads * 8 / 1024.0;

    public bool HasCounters => CpuMs is not null;

    /// <summary>
    /// The run between two readings of its session; only the elapsed time and rows when either
    /// reading is missing or they are of different sessions (the window reconnected).
    /// </summary>
    public static RunCost Between(SessionReading? before, SessionReading? after, TimeSpan elapsed, long? rows, string? note = null)
    {
        if (before is null || after is null || before.IsPartial || after.IsPartial ||
            before.SessionId != after.SessionId || before.LoginTime != after.LoginTime)
        {
            return new RunCost(elapsed, rows, null, null, null, null, Array.Empty<KeyValuePair<string, long>>(), note);
        }

        var waits = after.WaitsMs
            .Where(w => !Benign.Contains(w.Key))
            .Select(w => new KeyValuePair<string, long>(w.Key, w.Value - (before.WaitsMs.TryGetValue(w.Key, out var old) ? old : 0)))
            .Where(w => w.Value > 0)
            .OrderByDescending(w => w.Value)
            .ThenBy(w => w.Key, StringComparer.Ordinal)
            .ToList();
        return new RunCost(elapsed, rows, Math.Max(0, after.CpuMs - before.CpuMs), Math.Max(0, after.LogicalReads - before.LogicalReads),
            Math.Max(0, after.PhysicalReads - before.PhysicalReads), Math.Max(0, after.Writes - before.Writes), waits, note);
    }

    /// <summary>One line for the status bar: "2.1 s · CPU 840 ms · 45,210 reads (353 MB) · waits PAGEIOLATCH_SH 820 ms".</summary>
    public string Summary(IFormatProvider? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        var parts = new List<string> { Duration(Elapsed, culture) };
        if (HasCounters)
        {
            parts.Add("CPU " + Milliseconds(CpuMs!.Value, culture));
            parts.Add($"{Count(LogicalReads!.Value, "read", culture)} ({Megabytes(LogicalReadsMb!.Value, culture)})");
            if (Waits.Count > 0) parts.Add("waits " + string.Join(", ", Waits.Take(2).Select(w => $"{w.Key} {Milliseconds(w.Value, culture)}")));
        }
        else if (Note is not null)
        {
            parts.Add(Note);
        }

        return string.Join(" · ", parts);
    }

    /// <summary>"840 ms", "2.1 s", "12 s", "3 min 05 s".</summary>
    public static string Duration(TimeSpan elapsed, IFormatProvider? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        return elapsed.TotalSeconds < 1 ? Milliseconds((long)elapsed.TotalMilliseconds, culture)
            : elapsed.TotalSeconds < 10 ? elapsed.TotalSeconds.ToString("0.0", culture) + " s"
            : elapsed.TotalMinutes < 1 ? ((int)elapsed.TotalSeconds).ToString(culture) + " s"
            : $"{(int)elapsed.TotalMinutes} min {elapsed.Seconds:00} s";
    }

    /// <summary>"820 ms", "1,250 ms" (CPU and waits stay in ms, as SQL Server reports them).</summary>
    public static string Milliseconds(long ms, IFormatProvider? culture = null) => ms.ToString("N0", culture ?? CultureInfo.CurrentCulture) + " ms";

    /// <summary>"353 MB", "1.4 MB", "0.2 MB".</summary>
    public static string Megabytes(double mb, IFormatProvider? culture = null) =>
        mb.ToString(mb >= 10 ? "N0" : "0.0", culture ?? CultureInfo.CurrentCulture) + " MB";

    /// <summary>"1 read", "45,210 reads".</summary>
    public static string Count(long count, string noun, IFormatProvider? culture = null) =>
        count.ToString("N0", culture ?? CultureInfo.CurrentCulture) + " " + noun + (count == 1 ? "" : "s");
}
