using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Didyma.Core.Search;

/// <summary>Finds names, code and columns across one or more <see cref="CodeIndex"/>es and catalog-only objects.</summary>
public static class CodeSearch
{
    private const int MaxDetailLength = 200;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Runs <paramref name="query"/> over <paramref name="indexes"/> (one per database, plus any
    /// server-level objects such as job steps) and <paramref name="nameOnlyObjects"/> (catalog names
    /// with no definition), returning ordered, per-database-capped hits, or an <see cref="SearchResult.Error"/>
    /// for an invalid or too-expensive pattern.
    /// </summary>
    public static SearchResult Find(IEnumerable<CodeIndex> indexes, IEnumerable<CodeObject> nameOnlyObjects, SearchQuery query, CancellationToken ct)
    {
        var noHits = Array.Empty<SearchHit>();
        var noTruncation = new Dictionary<string, int>();

        if (string.IsNullOrWhiteSpace(query.Text))
        {
            return new SearchResult(noHits, noTruncation, null);
        }

        if (!TryCompile(query, out var compiled, out var compileError))
        {
            return new SearchResult(noHits, noTruncation, compileError);
        }

        var dbOrder = new Dictionary<string, int>();
        var seenKeys = new HashSet<(string Database, string Schema, string Name, CodeKind Kind, string Parent)>();
        var candidates = new List<CodeObject>();

        bool DbAllowed(string db) => query.Databases == null || query.Databases.Contains(db);
        bool KindAllowed(CodeKind k) => query.Kinds == null || query.Kinds.Contains(k);

        foreach (var index in indexes)
        {
            if (!dbOrder.ContainsKey(index.Database)) dbOrder[index.Database] = dbOrder.Count;
            if (!DbAllowed(index.Database)) continue;

            foreach (var obj in index.Objects)
            {
                if (!KindAllowed(obj.Kind)) continue;
                seenKeys.Add(DedupKey(obj));
                candidates.Add(obj);
            }
        }

        foreach (var obj in nameOnlyObjects)
        {
            if (!dbOrder.ContainsKey(obj.Database)) dbOrder[obj.Database] = dbOrder.Count;
            if (!DbAllowed(obj.Database) || !KindAllowed(obj.Kind)) continue;

            if (!seenKeys.Add(DedupKey(obj))) continue; // already reported from a code index

            candidates.Add(obj);
        }

        var hits = new List<SearchHit>();
        foreach (var obj in candidates)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                if (query.MatchOn != MatchOn.Code)
                {
                    var positions = ScanField(obj.Name, compiled, query.WholeWord);
                    if (positions.Count > 0)
                    {
                        hits.Add(BuildHit(obj, obj.Kind == CodeKind.Column ? "Column" : "Name", obj.Name, positions));
                    }
                }

                if (query.MatchOn != MatchOn.Name && obj.Definition != null)
                {
                    var positions = ScanField(obj.Definition, compiled, query.WholeWord);
                    if (positions.Count > 0)
                    {
                        hits.Add(BuildHit(obj, "Code", obj.Definition, positions));
                    }
                }
            }
            catch (RegexMatchTimeoutException)
            {
                return new SearchResult(noHits, noTruncation, "Search timed out: pattern too expensive");
            }
        }

        var ordered = hits
            .OrderBy(h => dbOrder[h.Object.Database])
            .ThenBy(h => MatchKindOrder(h.MatchKind))
            .ThenBy(h => (int)h.Object.Kind)
            .ThenBy(h => h.Object.Schema + "." + h.Object.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return Cap(ordered, query.PerDatabaseLimit);
    }

    /// <summary>Match offsets (and lengths) of <paramref name="query"/> in <paramref name="text"/>, for previews. Never throws.</summary>
    public static IReadOnlyList<(int Start, int Length)> Matches(string text, SearchQuery query)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrWhiteSpace(query.Text)) return Array.Empty<(int, int)>();
        if (!TryCompile(query, out var compiled, out _)) return Array.Empty<(int, int)>();

        try
        {
            return ScanField(text, compiled, query.WholeWord);
        }
        catch (RegexMatchTimeoutException)
        {
            return Array.Empty<(int, int)>();
        }
    }

    /// <summary>
    /// The identity an object is deduped on: same database, schema, name and kind, and — since a column
    /// name can repeat across tables in the same schema — the same parent too. Ordinal, case-insensitive.
    /// </summary>
    private static (string Database, string Schema, string Name, CodeKind Kind, string Parent) DedupKey(CodeObject obj) =>
        (obj.Database.ToUpperInvariant(), obj.Schema.ToUpperInvariant(), obj.Name.ToUpperInvariant(), obj.Kind, (obj.Parent ?? string.Empty).ToUpperInvariant());

    private static int MatchKindOrder(string matchKind) => matchKind switch
    {
        "Name" => 0,
        "Column" => 1,
        _ => 2, // Code
    };

    private static SearchResult Cap(List<SearchHit> orderedHits, int perDatabaseLimit)
    {
        if (perDatabaseLimit <= 0)
        {
            return new SearchResult(orderedHits, new Dictionary<string, int>(), null);
        }

        var kept = new List<SearchHit>();
        var truncated = new Dictionary<string, int>();
        string? currentDb = null;
        var countInDb = 0;

        foreach (var hit in orderedHits)
        {
            var db = hit.Object.Database;
            if (db != currentDb)
            {
                currentDb = db;
                countInDb = 0;
            }

            countInDb++;
            if (countInDb <= perDatabaseLimit)
            {
                kept.Add(hit);
            }
            else
            {
                truncated.TryGetValue(db, out var hidden);
                truncated[db] = hidden + 1;
            }
        }

        return new SearchResult(kept, truncated, null);
    }

    private static SearchHit BuildHit(CodeObject obj, string matchKind, string text, List<(int Start, int Length)> positions)
    {
        var (start, length) = positions[0];
        var firstLine = CountLines(text, start);
        var detail = BuildDetail(text, start, length);
        return new SearchHit(obj, matchKind, positions.Count, firstLine, detail, positions);
    }

    private static int CountLines(string text, int position)
    {
        var line = 1;
        var end = Math.Min(position, text.Length);
        for (var i = 0; i < end; i++)
        {
            if (text[i] == '\n') line++;
        }

        return line;
    }

    private static string BuildDetail(string text, int hitStart, int hitLength)
    {
        var lineStart = hitStart > 0 ? text.LastIndexOf('\n', hitStart - 1) + 1 : 0;
        var lineEnd = text.IndexOf('\n', hitStart);
        if (lineEnd < 0) lineEnd = text.Length;

        var line = text.Substring(lineStart, lineEnd - lineStart);
        var offsetInLine = hitStart - lineStart;
        return CenterTrim(line, offsetInLine);
    }

    private static string CenterTrim(string line, int offset)
    {
        var leadTrimmed = line.Length - line.TrimStart().Length;
        var trimmed = line.Trim();
        if (trimmed.Length <= MaxDetailLength) return trimmed;

        var adjustedOffset = Math.Max(0, Math.Min(offset - leadTrimmed, trimmed.Length));

        const int budget = MaxDetailLength - 2; // room for a leading and a trailing "…"
        var start = Math.Max(0, adjustedOffset - budget / 2);
        var end = Math.Min(trimmed.Length, start + budget);
        start = Math.Max(0, end - budget);

        var window = trimmed.Substring(start, end - start);
        var prefix = start > 0 ? "…" : string.Empty;
        var suffix = end < trimmed.Length ? "…" : string.Empty;
        return prefix + window + suffix;
    }

    private static List<(int Start, int Length)> ScanField(string? text, CompiledQuery compiled, bool wholeWord)
    {
        if (string.IsNullOrEmpty(text)) return new List<(int, int)>();

        var raw = RawMatches(text!, compiled);
        return wholeWord ? FilterWholeWord(text!, raw) : raw;
    }

    private static List<(int Start, int Length)> RawMatches(string text, CompiledQuery compiled)
    {
        var result = new List<(int, int)>();

        if (compiled.Mode == PatternMode.Plain)
        {
            var needle = compiled.PlainNeedle;
            if (needle.Length == 0) return result;

            var index = 0;
            while (index <= text.Length - needle.Length)
            {
                var found = text.IndexOf(needle, index, StringComparison.OrdinalIgnoreCase);
                if (found < 0) break;

                result.Add((found, needle.Length));
                index = found + needle.Length;
            }

            return result;
        }

        var match = compiled.Regex!.Match(text);
        while (match.Success)
        {
            result.Add((match.Index, match.Length));
            var next = match.Index + Math.Max(1, match.Length);
            if (next > text.Length) break;
            match = compiled.Regex!.Match(text, next);
        }

        return result;
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '@' || c == '#' || c == '$';

    private static List<(int Start, int Length)> FilterWholeWord(string text, List<(int Start, int Length)> raw)
    {
        if (raw.Count == 0) return raw;

        var result = new List<(int, int)>(raw.Count);
        foreach (var (start, length) in raw)
        {
            var before = start == 0 || !IsWordChar(text[start - 1]);
            var afterIndex = start + length;
            var after = afterIndex >= text.Length || !IsWordChar(text[afterIndex]);
            if (before && after) result.Add((start, length));
        }

        return result;
    }

    private static bool TryCompile(SearchQuery query, out CompiledQuery compiled, out string? error)
    {
        error = null;

        if (query.Mode == PatternMode.Plain)
        {
            compiled = new CompiledQuery(PatternMode.Plain, query.Text, null);
            return true;
        }

        var pattern = query.Mode == PatternMode.Wildcards ? TranslateWildcard(query.Text) : query.Text;

        try
        {
            var regex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);
            compiled = new CompiledQuery(query.Mode, query.Text, regex);
            return true;
        }
        catch (ArgumentException ex)
        {
            compiled = new CompiledQuery(query.Mode, string.Empty, null);
            error = $"Invalid pattern: {ex.Message}";
            return false;
        }
    }

    private static string TranslateWildcard(string pattern)
    {
        var sb = new StringBuilder();
        var i = 0;
        while (i < pattern.Length)
        {
            var c = pattern[i];
            if (c == '*')
            {
                sb.Append(".*");
                i++;
            }
            else if (c == '?')
            {
                sb.Append('.');
                i++;
            }
            else if (c == '[')
            {
                var close = pattern.IndexOf(']', i + 1);
                if (close < 0)
                {
                    sb.Append(Regex.Escape("["));
                    i++;
                }
                else
                {
                    var content = pattern.Substring(i + 1, close - i - 1);
                    if (content == "*" || content == "?")
                    {
                        sb.Append(Regex.Escape(content));
                    }
                    else
                    {
                        sb.Append('[').Append(content).Append(']');
                    }

                    i = close + 1;
                }
            }
            else
            {
                sb.Append(Regex.Escape(c.ToString()));
                i++;
            }
        }

        return sb.ToString();
    }

    private readonly struct CompiledQuery
    {
        public CompiledQuery(PatternMode mode, string plainNeedle, Regex? regex)
        {
            Mode = mode;
            PlainNeedle = plainNeedle;
            Regex = regex;
        }

        public PatternMode Mode { get; }

        public string PlainNeedle { get; }

        public Regex? Regex { get; }
    }
}
