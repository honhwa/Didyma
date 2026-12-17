using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Didyma.Core.Insights;

/// <summary>The SET STATISTICS IO counters of one table (or worktable) over a whole run.</summary>
public sealed record TableIo(string Table, long ScanCount, long LogicalReads, long PhysicalReads, long ReadAheadReads, long LobLogicalReads, long LobPhysicalReads)
{
    public TableIo Add(TableIo other) => new(Table, ScanCount + other.ScanCount, LogicalReads + other.LogicalReads, PhysicalReads + other.PhysicalReads,
        ReadAheadReads + other.ReadAheadReads, LobLogicalReads + other.LobLogicalReads, LobPhysicalReads + other.LobPhysicalReads);
}

/// <summary>One "SQL Server Execution Times" block: a statement's CPU and elapsed time, and the logical reads reported before it.</summary>
public sealed record StatementTime(int Number, long CpuMs, long ElapsedMs, long LogicalReads);

/// <summary>
/// SET STATISTICS IO and SET STATISTICS TIME output, as SQL Server writes it to the Messages
/// tab in English, turned into a table per object and the times of each statement. Lines it
/// does not know (rows affected, PRINT output, other languages) are skipped.
/// </summary>
public sealed class StatisticsReport
{
    private static readonly Regex TableLine = new(@"^\s*Table '(?<name>(?:[^']|'')+)'\.\s*(?<pairs>.*)$", RegexOptions.CultureInvariant);
    private static readonly Regex Pair = new(@"^\s*(?<key>[A-Za-z][A-Za-z -]*?)\s+(?<value>\d+)\.?\s*$", RegexOptions.CultureInvariant);
    private static readonly Regex Times = new(@"CPU time = (?<cpu>\d+) ms,\s*elapsed time = (?<elapsed>\d+) ms", RegexOptions.CultureInvariant);

    private StatisticsReport(IReadOnlyList<TableIo> tables, IReadOnlyList<StatementTime> statements, long compileCpuMs, long compileElapsedMs)
    {
        Tables = tables;
        Statements = statements;
        CompileCpuMs = compileCpuMs;
        CompileElapsedMs = compileElapsedMs;
        Total = tables.Aggregate(new TableIo("Total", 0, 0, 0, 0, 0, 0), (sum, t) => sum.Add(t) with { Table = "Total" });
    }

    /// <summary>Each object once, most logical reads first.</summary>
    public IReadOnlyList<TableIo> Tables { get; }

    public TableIo Total { get; }

    public IReadOnlyList<StatementTime> Statements { get; }

    /// <summary>Parse and compile time, summed over the run.</summary>
    public long CompileCpuMs { get; }

    public long CompileElapsedMs { get; }

    public bool IsEmpty => Tables.Count == 0 && Statements.Count == 0;

    /// <summary>The object's share of all logical reads (LOB reads included), 0 to 1.</summary>
    public double Share(TableIo table) =>
        Total.LogicalReads + Total.LobLogicalReads == 0 ? 0 : (double)(table.LogicalReads + table.LobLogicalReads) / (Total.LogicalReads + Total.LobLogicalReads);

    public static StatisticsReport Parse(string text)
    {
        var tables = new Dictionary<string, TableIo>(StringComparer.OrdinalIgnoreCase);
        var statements = new List<StatementTime>();
        long compileCpu = 0, compileElapsed = 0, readsSinceLast = 0;
        var compiling = false;

        foreach (var line in text.Split('\n'))
        {
            if (line.IndexOf("parse and compile time", StringComparison.Ordinal) >= 0)
            {
                compiling = true;
            }
            else if (line.IndexOf("SQL Server Execution Times", StringComparison.Ordinal) >= 0)
            {
                compiling = false;
            }
            else if (Times.Match(line) is { Success: true } times)
            {
                var cpu = long.Parse(times.Groups["cpu"].Value, CultureInfo.InvariantCulture);
                var elapsed = long.Parse(times.Groups["elapsed"].Value, CultureInfo.InvariantCulture);
                if (compiling)
                {
                    compileCpu += cpu;
                    compileElapsed += elapsed;
                }
                else
                {
                    statements.Add(new StatementTime(statements.Count + 1, cpu, elapsed, readsSinceLast));
                    readsSinceLast = 0;
                }
            }
            else if (TableLine.Match(line) is { Success: true } table && Counters(Name(table.Groups["name"].Value), table.Groups["pairs"].Value) is { } io)
            {
                tables[io.Table] = tables.TryGetValue(io.Table, out var seen) ? seen.Add(io) : io;
                readsSinceLast += io.LogicalReads + io.LobLogicalReads;
            }
        }

        var ordered = tables.Values.OrderByDescending(t => t.LogicalReads + t.LobLogicalReads).ThenBy(t => t.Table, StringComparer.OrdinalIgnoreCase).ToList();
        return new StatisticsReport(ordered, statements, compileCpu, compileElapsed);
    }

    /// <summary>"Scan count 1, logical reads 5, …" by name; null when none is known.</summary>
    private static TableIo? Counters(string table, string pairs)
    {
        long scans = 0, logical = 0, physical = 0, readAhead = 0, lobLogical = 0, lobPhysical = 0;
        var known = false;
        foreach (var part in pairs.Split(','))
        {
            if (Pair.Match(part) is not { Success: true } pair) continue;
            var value = long.Parse(pair.Groups["value"].Value, CultureInfo.InvariantCulture);
            switch (pair.Groups["key"].Value.ToLowerInvariant())
            {
                case "scan count": scans = value; break;
                case "logical reads": logical = value; break;
                case "physical reads": physical = value; break;
                case "read-ahead reads": readAhead = value; break;
                case "lob logical reads": lobLogical = value; break;
                case "lob physical reads": lobPhysical = value; break;
                default: continue;
            }

            known = true;
        }

        return known ? new TableIo(table, scans, logical, physical, readAhead, lobLogical, lobPhysical) : null;
    }

    /// <summary>A #temp table's name without the padding SQL Server gives it ("#Legs_____…_00000000001A").</summary>
    private static string Name(string quoted)
    {
        var name = quoted.Replace("''", "'");
        var padding = name.StartsWith("#", StringComparison.Ordinal) ? name.IndexOf("___", StringComparison.Ordinal) : -1;
        return padding > 1 ? name.Substring(0, padding) : name;
    }
}
