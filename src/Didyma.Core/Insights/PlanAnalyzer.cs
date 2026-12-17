using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Didyma.Core.Insights;

public enum FindingKind
{
    MissingIndex,
    ImplicitConversion,
    Lookup,
    Scan,
    Spill,
    RowEstimate,
    MemoryGrant,
    NoJoinPredicate,
    ParallelSkew,
}

/// <summary>One thing worth fixing in a plan.</summary>
/// <param name="Statement">1-based, counting the statements that have a plan, as SSMS's "Query 1, Query 2".</param>
/// <param name="NodeId">The operator's NodeId in the plan; null for the whole statement.</param>
/// <param name="Cost">The estimated cost the finding is about, to rank findings; not shown.</param>
/// <param name="Fix">A statement ready to run, such as CREATE INDEX; null when there is none.</param>
public sealed record PlanFinding(FindingKind Kind, string Title, string Advice, int Statement, string StatementText, int? NodeId, string? Operator, double Cost, string? Fix = null);

/// <param name="IsActual">An actual plan (with run-time counters) rather than an estimated one.</param>
/// <param name="Statements">The text of each statement that has a plan, in order.</param>
public sealed record PlanAnalysis(bool IsActual, IReadOnlyList<string> Statements, IReadOnlyList<PlanFinding> Findings);

/// <summary>
/// Reads showplan XML (estimated or actual) and lists what is worth fixing, most costly first:
/// missing indexes with their CREATE INDEX, implicit conversions that change the plan, key and
/// RID lookups, scans of large tables, spills to tempdb, row estimates far from the actual
/// rows, memory grant warnings, joins without a predicate and parallelism skew.
/// </summary>
public static class PlanAnalyzer
{
    public const string Namespace = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    /// <summary>Scans that read fewer rows than this are not worth a finding.</summary>
    public const long LargeScanRows = 100_000;

    /// <summary>Estimates this many times off the actual rows (either way) are a finding, when either side reaches <see cref="SkewFloorRows"/>.</summary>
    public const double SkewFactor = 10;

    public const long SkewFloorRows = 1_000;

    private static readonly XNamespace Ns = Namespace;
    private static readonly Regex ConvertImplicit = new(@"CONVERT_IMPLICIT\((?<type>[^,]+),(?<expression>.+?),\d+\)", RegexOptions.CultureInvariant);

    /// <summary>Analyzes one or more showplan documents (one per batch); statements are numbered across them.</summary>
    /// <exception cref="FormatException">A document is not showplan XML.</exception>
    public static PlanAnalysis Analyze(IEnumerable<string> showplans, IFormatProvider? culture = null)
    {
        var context = new Context(culture ?? CultureInfo.CurrentCulture);
        foreach (var xml in showplans)
        {
            XDocument document;
            try
            {
                document = XDocument.Parse(xml.Trim());
            }
            catch (Exception ex) when (ex is System.Xml.XmlException or InvalidOperationException)
            {
                throw new FormatException("This is not showplan XML: " + ex.Message, ex);
            }

            if (document.Root?.Name != Ns + "ShowPlanXML") throw new FormatException("This is not showplan XML: its root is not ShowPlanXML.");
            foreach (var plan in document.Descendants(Ns + "QueryPlan")) context.Statement(plan);
        }

        var findings = context.Findings.OrderByDescending(f => f.Cost).ThenBy(f => f.Statement).ThenBy(f => f.Kind).ToList();
        return new PlanAnalysis(context.IsActual, context.Texts, findings);
    }

    public static PlanAnalysis Analyze(string showplan, IFormatProvider? culture = null) => Analyze(new[] { showplan }, culture);

    private sealed class Context
    {
        private readonly IFormatProvider _culture;

        public Context(IFormatProvider culture) => _culture = culture;

        public List<PlanFinding> Findings { get; } = new();
        public List<string> Texts { get; } = new();
        public bool IsActual { get; private set; }

        private string N(double value) => value.ToString("N0", _culture);

        public void Statement(XElement plan)
        {
            var statement = plan.Ancestors().FirstOrDefault(a => a.Attribute("StatementText") is not null);
            var text = Flatten((string?)statement?.Attribute("StatementText") ?? "");
            Texts.Add(text);
            var number = Texts.Count;
            // Operators of this plan only: a UDF's own plan inside it is a statement of its own.
            var relOps = plan.Descendants(Ns + "RelOp").Where(r => r.Ancestors(Ns + "QueryPlan").First() == plan).ToList();
            var cost = Double(statement, "StatementSubTreeCost") ?? relOps.Take(1).Sum(r => Double(r, "EstimatedTotalSubtreeCost") ?? 0);
            var actual = relOps.Any(r => r.Element(Ns + "RunTimeInformation") is not null);
            IsActual |= actual;

            void Add(FindingKind kind, string title, string advice, XElement? node, double weight, string? fix = null) =>
                Findings.Add(new PlanFinding(kind, title, advice, number, text, (int?)node?.Attribute("NodeId"), node is null ? null : OperatorName(node), weight, fix));

            var missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var created = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var group in plan.Elements(Ns + "MissingIndexes").Elements(Ns + "MissingIndexGroup"))
            {
                var impact = Double(group, "Impact") ?? 0;
                // SQL Server can suggest the same index twice in one statement.
                foreach (var index in group.Elements(Ns + "MissingIndex").Where(i => created.Add(CreateIndex(i))))
                {
                    var table = $"{index.Attribute("Schema")?.Value}.{index.Attribute("Table")?.Value}";
                    missing.Add(table);
                    var node = relOps.FirstOrDefault(r => IsScanOf(r, index)) ?? relOps.FirstOrDefault(r => ObjectOf(r) is { } o && SameTable(o, index));
                    Add(FindingKind.MissingIndex, $"Missing index on {Plain(table)}",
                        $"SQL Server estimates this index would cut the statement's cost by {impact.ToString("0", _culture)}%: check it against the table's other indexes, then create it.",
                        node, cost, CreateIndex(index));
                }
            }

            var converts = new HashSet<string>(StringComparer.Ordinal);
            foreach (var warning in plan.Elements(Ns + "Warnings").Elements(Ns + "PlanAffectingConvert"))
            {
                var issue = (string?)warning.Attribute("ConvertIssue") ?? "";
                if (ConvertImplicit.Match((string?)warning.Attribute("Expression") ?? "") is not { Success: true } match || !converts.Add(issue + match.Value)) continue;
                var column = LastName(match.Groups["expression"].Value);
                var type = match.Groups["type"].Value;
                var node = relOps.Where(r => r.Descendants(Ns + "ScalarOperator").Any(s => ((string?)s.Attribute("ScalarString") ?? "").Contains(match.Value)))
                    .OrderByDescending(r => r.Ancestors(Ns + "RelOp").Count())
                    .FirstOrDefault();
                var seek = issue.IndexOf("Seek", StringComparison.OrdinalIgnoreCase) >= 0;
                Add(FindingKind.ImplicitConversion, $"Implicit conversion of {column} to {type}",
                    $"Compare {column} with a value of its own type, not {type}, so SQL Server can " +
                    (seek ? "seek an index on it instead of converting every row." : "use its statistics for the row estimate."),
                    node, Double(node, "EstimatedTotalSubtreeCost") ?? cost);
            }

            foreach (var warning in plan.Elements(Ns + "Warnings").Elements(Ns + "MemoryGrantWarning"))
            {
                var kind = (string?)warning.Attribute("GrantWarningKind") ?? "Memory grant";
                var granted = Kilobytes(Double(warning, "GrantedMemory") ?? 0);
                var used = Kilobytes(Double(warning, "MaxUsedMemory") ?? 0);
                var advice = kind.IndexOf("Excessive", StringComparison.OrdinalIgnoreCase) >= 0
                    ? "The grant was sized for far more rows than came: fix the row estimates so other queries are not kept waiting for memory."
                    : "The grant was too small for the rows that came: fix the row estimates so it is sized right from the start.";
                var consumer = relOps.FirstOrDefault(r => r.Element(Ns + "MemoryFractions") is not null) ?? relOps.FirstOrDefault();
                Add(FindingKind.MemoryGrant, $"{kind}: {granted} granted, {used} used", advice, consumer, cost);
            }

            var skewed = new HashSet<XElement>();
            var parallelSkewed = new HashSet<XElement>();
            if (actual)
            {
                foreach (var relOp in relOps)
                {
                    if (RowSkew(relOp) is not null) skewed.Add(relOp);
                    if (ThreadSkew(relOp) is not null) parallelSkewed.Add(relOp);
                }
            }

            foreach (var relOp in relOps)
            {
                var weight = Double(relOp, "EstimatedTotalSubtreeCost") ?? 0;
                var name = OperatorName(relOp);
                var target = ObjectOf(relOp) is { } o ? Plain($"{o.Attribute("Schema")?.Value}.{o.Attribute("Table")?.Value}") : null;
                var executions = actual ? Sum(relOp, "ActualExecutions") : (Double(relOp, "EstimateRebinds") ?? 0) + (Double(relOp, "EstimateRewinds") ?? 0) + 1;

                if (name is "Key Lookup" or "RID Lookup")
                {
                    var columns = relOp.Elements(Ns + "OutputList").Elements(Ns + "ColumnReference").Select(c => (string?)c.Attribute("Column")).OfType<string>().Distinct().ToList();
                    var seekIndex = SeekIndex(relOp);
                    Add(FindingKind.Lookup, $"{name} on {target}, {(actual ? "" : "about ")}{N(executions)} {(Math.Round(executions) == 1 ? "execution" : "executions")}",
                        columns.Count == 0
                            ? $"Each row the seek finds costs another read of the table: make {seekIndex ?? "the index it seeks on"} cover the query."
                            : $"Add {string.Join(", ", columns)} to the INCLUDE list of {seekIndex ?? "the index the query seeks on"} so the seek covers the query without a lookup per row.",
                        relOp, weight);
                }

                if (name is "Table Scan" or "Clustered Index Scan" && RowsRead(relOp, actual) is var rows && rows >= LargeScanRows)
                {
                    var filters = relOp.Elements().Elements(Ns + "Predicate").Descendants(Ns + "ColumnReference")
                        .Where(c => c.Attribute("Table") is not null).Select(c => (string?)c.Attribute("Column")).OfType<string>().Distinct().ToList();
                    var advice = target is not null && missing.Contains(Bracketed(ObjectOf(relOp)!))
                        ? "The missing index suggested for this table would let SQL Server seek instead of reading every row."
                        : filters.Count > 0
                            ? $"It filters on {string.Join(", ", filters)}: an index on {(filters.Count == 1 ? "that column" : "those columns")} lets SQL Server seek instead of reading every row."
                            : "It reads the whole table: add a selective WHERE clause an index can seek on, unless the query needs every row.";
                    Add(FindingKind.Scan, $"{name} of {target} reads {(actual ? "" : "about ")}{N(rows)} rows", advice, relOp, weight);
                }

                var warnings = relOp.Element(Ns + "Warnings");
                if (warnings?.Element(Ns + "SpillToTempDb") is { } spill)
                {
                    var details = warnings.Elements().FirstOrDefault(e => e.Name.LocalName.EndsWith("SpillDetails", StringComparison.Ordinal));
                    var written = Double(details, "WritesToTempDb") is { } pages ? $", {Kilobytes(pages * 8)} written" : "";
                    var estimated = (Double(relOp, "EstimateRows") ?? 0) * Math.Max(1, executions);
                    var got = Sum(relOp, "ActualRows");
                    var advice = got > 2 * estimated
                        ? $"It was sized for {N(estimated)} estimated rows but got {N(got)}: fix that estimate (statistics, parameter values) so the memory grant fits."
                        : "Its memory grant was too small for the rows it got: process fewer rows or columns here, or look for a grant cap (Resource Governor, MAX_GRANT_PERCENT).";
                    Add(FindingKind.Spill, $"{name} spilled to tempdb (level {spill.Attribute("SpillLevel")?.Value ?? "1"}{written})", advice, relOp, weight);
                }

                if (IsTrue(warnings?.Attribute("NoJoinPredicate")))
                {
                    Add(FindingKind.NoJoinPredicate, $"{name} joins without a predicate",
                        "Every row of one input meets every row of the other: add the missing ON condition, or write CROSS JOIN if that is meant.", relOp, weight);
                }

                // Only where a skew starts: the operators above it inherit it.
                if (skewed.Contains(relOp) && !Children(relOp).Any(skewed.Contains) && RowSkew(relOp) is { } skew)
                {
                    var factor = Math.Max(skew.Actual, 1) / Math.Max(skew.Estimated, 1);
                    var off = factor >= 1 ? factor : 1 / factor;
                    Add(FindingKind.RowEstimate, $"{name}{(target is null ? "" : " of " + target)}: estimated {N(skew.Estimated)} rows, got {N(skew.Actual)} ({N(off)}x)",
                        Sniffed(plan) is { } parameter
                            ? $"The plan was compiled for {parameter}: if the values vary this much, consider OPTION (RECOMPILE)."
                            : "Update the statistics of the tables it reads, or simplify its predicate, so the optimizer sizes the plan for the real rows.",
                        relOp, weight);
                }

                if (parallelSkewed.Contains(relOp) && !Children(relOp).Any(parallelSkewed.Contains) && ThreadSkew(relOp) is { } threads)
                {
                    Add(FindingKind.ParallelSkew, $"{name}: one of {threads.Threads} threads handled {(threads.Share * 100).ToString("0", _culture)}% of the rows",
                        "The rows are not spread over the threads, so this part runs almost serially: look at the column it repartitions on, which most rows share.",
                        relOp, weight);
                }
            }
        }

        private string Kilobytes(double kb) =>
            kb >= 1024 * 1024 ? (kb / 1024 / 1024).ToString("0.0", _culture) + " GB"
            : kb >= 1024 ? (kb / 1024).ToString(kb >= 10 * 1024 ? "N0" : "0.0", _culture) + " MB"
            : N(kb) + " KB";
    }

    /// <summary>The CREATE INDEX for a MissingIndex element: equality, then inequality columns as keys, the rest included.</summary>
    internal static string CreateIndex(XElement index)
    {
        List<string> Columns(string usage) => index.Elements(Ns + "ColumnGroup").Where(g => (string?)g.Attribute("Usage") == usage)
            .Elements(Ns + "Column").Select(c => (string?)c.Attribute("Name")).OfType<string>().ToList();

        var keys = Columns("EQUALITY").Concat(Columns("INEQUALITY")).ToList();
        var include = Columns("INCLUDE");
        var table = (string?)index.Attribute("Table") ?? "";
        var name = "IX_" + Unbracket(table) + string.Concat(keys.Select(k => "_" + Unbracket(k)));
        if (name.Length > 128) name = name.Substring(0, 128);
        var target = string.Join(".", new[] { index.Attribute("Database"), index.Attribute("Schema"), index.Attribute("Table") }.Where(a => a is not null).Select(a => a!.Value));
        return $"CREATE NONCLUSTERED INDEX [{name.Replace("]", "]]")}] ON {target} ({string.Join(", ", keys)})" +
               (include.Count > 0 ? $" INCLUDE ({string.Join(", ", include)})" : "") + ";";
    }

    /// <summary>The operator's name as SSMS shows it: a seek that looks rows up is a Key Lookup.</summary>
    private static string OperatorName(XElement relOp)
    {
        var physical = (string?)relOp.Attribute("PhysicalOp") ?? "";
        return relOp.Element(Ns + "IndexScan") is { } scan && IsTrue(scan.Attribute("Lookup")) && physical.StartsWith("Clustered", StringComparison.Ordinal) ? "Key Lookup" : physical;
    }

    private static XElement? ObjectOf(XElement relOp) =>
        relOp.Elements().FirstOrDefault(e => e.Name.LocalName is "IndexScan" or "TableScan")?.Element(Ns + "Object");

    private static bool IsScanOf(XElement relOp, XElement missingIndex) =>
        ((string?)relOp.Attribute("PhysicalOp"))?.EndsWith("Scan", StringComparison.Ordinal) == true && ObjectOf(relOp) is { } o && SameTable(o, missingIndex);

    private static bool SameTable(XElement a, XElement b) =>
        string.Equals((string?)a.Attribute("Schema"), (string?)b.Attribute("Schema"), StringComparison.OrdinalIgnoreCase) &&
        string.Equals((string?)a.Attribute("Table"), (string?)b.Attribute("Table"), StringComparison.OrdinalIgnoreCase);

    /// <summary>The index the seek on the other side of a lookup's join uses, as [name].</summary>
    private static string? SeekIndex(XElement lookup)
    {
        var join = lookup.Ancestors(Ns + "RelOp").FirstOrDefault();
        var outer = join is null ? null : Children(join).FirstOrDefault(c => c != lookup);
        return outer?.DescendantsAndSelf(Ns + "RelOp").Select(ObjectOf).FirstOrDefault(o => o?.Attribute("Index") is not null)?.Attribute("Index")!.Value;
    }

    /// <summary>The operators right below this one.</summary>
    private static IEnumerable<XElement> Children(XElement relOp) =>
        relOp.Descendants(Ns + "RelOp").Where(d => d.Ancestors(Ns + "RelOp").First() == relOp);

    private static double RowsRead(XElement relOp, bool actual)
    {
        if (actual)
        {
            var read = Sum(relOp, "ActualRowsRead");
            return read > 0 ? read : Sum(relOp, "ActualRows");
        }

        var perExecution = Double(relOp, "EstimatedRowsRead") ?? Double(relOp, "TableCardinality") ?? Double(relOp, "EstimateRows") ?? 0;
        return perExecution * ((Double(relOp, "EstimateRebinds") ?? 0) + (Double(relOp, "EstimateRewinds") ?? 0) + 1);
    }

    private static (double Estimated, double Actual)? RowSkew(XElement relOp)
    {
        var executions = Sum(relOp, "ActualExecutions");
        if (executions == 0) return null;
        var estimated = (Double(relOp, "EstimateRows") ?? 0) * executions;
        var got = Sum(relOp, "ActualRows");
        var high = Math.Max(estimated, got);
        var low = Math.Max(Math.Min(estimated, got), 1);
        return high >= SkewFloorRows && high / low > SkewFactor ? (estimated, got) : null;
    }

    /// <summary>When one worker thread handled at least twice its share of 10,000 rows or more.</summary>
    private static (int Threads, double Share)? ThreadSkew(XElement relOp)
    {
        var rows = relOp.Elements(Ns + "RunTimeInformation").Elements(Ns + "RunTimeCountersPerThread")
            .Where(t => (int?)t.Attribute("Thread") > 0).Select(t => Double(t, "ActualRows") ?? 0).ToList();
        var total = rows.Sum();
        if (rows.Count < 2 || total < 10_000) return null;
        var max = rows.Max();
        return max >= 2 * total / rows.Count ? (rows.Count, max / total) : null;
    }

    /// <summary>"@w = (2999.50), run with (0.00)" for the first parameter whose compiled and run-time values differ.</summary>
    private static string? Sniffed(XElement plan) =>
        plan.Elements(Ns + "ParameterList").Elements(Ns + "ColumnReference")
            .Where(p => p.Attribute("ParameterCompiledValue") is not null && p.Attribute("ParameterRuntimeValue") is not null &&
                        (string?)p.Attribute("ParameterCompiledValue") != (string?)p.Attribute("ParameterRuntimeValue"))
            .Select(p => $"{p.Attribute("Column")?.Value} = {p.Attribute("ParameterCompiledValue")?.Value} but ran with {p.Attribute("ParameterRuntimeValue")?.Value}")
            .FirstOrDefault();

    private static double Sum(XElement relOp, string counter) =>
        relOp.Elements(Ns + "RunTimeInformation").Elements(Ns + "RunTimeCountersPerThread").Sum(t => Double(t, counter) ?? 0);

    private static double? Double(XElement? element, string attribute) =>
        element?.Attribute(attribute) is { } a && double.TryParse(a.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static bool IsTrue(XAttribute? attribute) => attribute?.Value is "1" or "true";

    private static string Bracketed(XElement o) => $"{o.Attribute("Schema")?.Value}.{o.Attribute("Table")?.Value}";

    /// <summary>[dbo].[Leg] as dbo.Leg.</summary>
    private static string Plain(string bracketed) => string.Join(".", bracketed.Split('.').Select(Unbracket));

    private static string Unbracket(string name) => name.StartsWith("[", StringComparison.Ordinal) && name.EndsWith("]", StringComparison.Ordinal)
        ? name.Substring(1, name.Length - 2).Replace("]]", "]")
        : name;

    /// <summary>The last part of [db].[schema].[table].[column], unbracketed; the whole expression when it is not a name.</summary>
    private static string LastName(string expression)
    {
        var dot = expression.LastIndexOf("].[", StringComparison.Ordinal);
        return Unbracket(dot >= 0 ? expression.Substring(dot + 2) : expression);
    }

    // A statement after another on the same line keeps the separator in front of it in the plan.
    private static string Flatten(string text) => Regex.Replace(text, @"\s+", " ").Trim().TrimStart(';', ' ');
}
