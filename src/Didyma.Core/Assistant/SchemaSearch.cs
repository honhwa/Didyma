using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Didyma.Core.Catalog;
using Didyma.Core.Matching;
using Newtonsoft.Json.Linq;

namespace Didyma.Core.Assistant;

/// <summary>The assistant's view of the catalogs: finding objects from spoken or typed shorthand, and describing one.</summary>
public static class SchemaSearch
{
    /// <summary>
    /// Up to <paramref name="max"/> databases and objects that <paramref name="text"/> names, best first:
    /// <see cref="NameMatcher"/> scores database names, object names and schema.name, for the text as
    /// given and with its spaces removed ("flight leg" → FlightLeg). Names that speech recognition
    /// garbled ("arrow ops archive" → AeroOpsArchive, "flight legs" → FlightLeg) are found by how alike
    /// their letters and words are (<see cref="Similarity"/>), so the closest names come back even when
    /// nothing matches as typed. Ties keep catalog order, so the current database (first) wins.
    /// <paramref name="kind"/>: database, table, view, synonym, procedure or function; null for any.
    /// </summary>
    public static IReadOnlyList<JObject> Find(IReadOnlyList<DatabaseCatalog> catalogs, string text, string? kind, int max = 10)
    {
        var typed = text.Trim();
        var compact = typed.Replace(" ", "");
        if (compact.Length == 0) return Array.Empty<JObject>();
        // Two letters are initials or a prefix, not a spoken word.
        var spoken = compact.Length >= 3 ? Words(typed) : null;
        var schemas = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        var hits = new List<(int Score, string Match, DatabaseCatalog Catalog, DbObject? Object)>();
        foreach (var catalog in catalogs)
        {
            if (Wants(kind, "database"))
            {
                var (score, match) = Best(Score(typed, compact, catalog.Name), spoken is null ? 0 : Similarity(spoken, Words(catalog.Name)));
                if (score > 0) hits.Add((score, match, catalog, null));
            }

            foreach (var obj in catalog.Objects)
            {
                if (!Wants(kind, KindName(obj.Kind))) continue;
                var similar = 0.0;
                if (spoken is not null)
                {
                    var name = Words(obj.Name);
                    similar = Similarity(spoken, name);
                    // More words than the name has: the schema may be among them ("ops flight leg").
                    if (spoken.Count > name.Count)
                    {
                        if (!schemas.TryGetValue(obj.Schema, out var schema)) schemas[obj.Schema] = schema = Words(obj.Schema);
                        similar = Math.Max(similar, Similarity(spoken, schema.Concat(name).ToList()));
                    }
                }

                var (score, match) = Best(Math.Max(Score(typed, compact, obj.Name), Score(typed, compact, obj.Schema + "." + obj.Name)), similar);
                if (score > 0) hits.Add((score, match, catalog, obj));
            }
        }

        // OrderByDescending is a stable sort.
        return hits.OrderByDescending(h => h.Score).Take(max).Select(h => Hit(h.Match, h.Catalog, h.Object)).ToList();
    }

    /// <summary>
    /// A short note for the models' context: every database on the server, and the tables and views of
    /// <paramref name="database"/> as schema.name when there are at most <paramref name="maxObjects"/>, else its
    /// schemas and how many there are. Names only, which every data level allows.
    /// </summary>
    public static string Overview(IReadOnlyList<DatabaseCatalog> catalogs, string? database, int maxObjects = 300)
    {
        var text = new StringBuilder("Databases on this server: ").Append(string.Join(", ", catalogs.Select(c => c.Name))).Append('.');
        var current = catalogs.FirstOrDefault(c => string.Equals(c.Name, database, StringComparison.OrdinalIgnoreCase));
        if (current is null) return text.ToString();

        text.Append(" The query window's database is ").Append(current.Name);
        var tables = current.Objects.Where(o => o.Kind is ObjectKind.Table or ObjectKind.View).ToList();
        if (tables.Count == 0) return text.Append('.').ToString();
        if (tables.Count <= maxObjects)
        {
            var names = tables.Select(o => o.Schema + "." + o.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase);
            return text.Append("; its tables and views: ").Append(string.Join(", ", names)).Append('.').ToString();
        }

        var schemas = tables.Select(o => o.Schema).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(s => s, StringComparer.OrdinalIgnoreCase);
        return text.Append("; it has ").Append(tables.Count.ToString("N0", CultureInfo.InvariantCulture))
            .Append(" tables and views in the schemas ").Append(string.Join(", ", schemas)).Append("; find them with find_objects.").ToString();
    }

    /// <summary>
    /// How alike spoken words are to a name's words, 0–1: the better of their letters run together and their words
    /// paired up (each with its closest word on the other side, both ways; the weaker way counts, so neither a word
    /// left unheard nor one too many passes). Letters compare by <see cref="Ratio"/>.
    /// </summary>
    internal static double Similarity(IReadOnlyList<string> spoken, IReadOnlyList<string> name)
    {
        if (spoken.Count == 0 || name.Count == 0) return 0;

        // Each pair once (the ratio is symmetric): the best for every spoken word, and for every name word.
        var nameBest = new double[name.Count];
        var spokenSum = 0.0;
        foreach (var word in spoken)
        {
            var best = 0.0;
            for (var j = 0; j < name.Count; j++)
            {
                var ratio = Ratio(word, name[j]);
                best = Math.Max(best, ratio);
                nameBest[j] = Math.Max(nameBest[j], ratio);
            }

            spokenSum += best;
        }

        var paired = Math.Min(spokenSum / spoken.Count, nameBest.Sum() / name.Count);
        return Math.Max(Ratio(string.Concat(spoken), string.Concat(name)), paired);
    }

    /// <summary>1 less the edit distance over the longer length: 1 for the same letters, 0 for nothing in common.</summary>
    private static double Ratio(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return 0;
        // Thousands of names per search: the two rows are reused rather than allocated for each pair.
        if (s_previous is null || s_previous.Length <= b.Length) (s_previous, s_current) = (new int[b.Length + 16], new int[b.Length + 16]);
        var (previous, current) = (s_previous, s_current!);
        for (var j = 0; j <= b.Length; j++) previous[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                current[j] = Math.Min(Math.Min(current[j - 1], previous[j]) + 1, previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            }

            (previous, current) = (current, previous);
        }

        return 1 - (double)previous[b.Length] / Math.Max(a.Length, b.Length);
    }

    [ThreadStatic] private static int[]? s_previous, s_current;

    /// <summary>A name's words in lower case, letters and digits only: "AeroOpsArchive" → aero, ops, archive.</summary>
    private static List<string> Words(string name) => NameWords.Split(name).Select(w => w.ToLowerInvariant()).ToList();

    /// <summary>
    /// The better of a <see cref="NameMatcher"/> score (its class times 1000, less the name's length) and a similarity,
    /// with what matched. A similarity from 0.5 up ranks between a later-word-prefix match and a substring
    /// (4000–6000); one from 0.3 up still comes, behind every match NameMatcher finds.
    /// </summary>
    private static (int Score, string Match) Best(int score, double similarity)
    {
        var similar = similarity >= 0.5 ? 2000 + (int)(similarity * 4000) : similarity >= 0.3 ? (int)(similarity * 1000) : 0;
        if (similar <= score) return (score, MatchName(score));
        return (similar, similarity >= 0.5 ? "similar" : "loosely similar");
    }

    /// <summary>
    /// An object's kind, description, columns (at most <paramref name="maxColumns"/>, then
    /// "moreColumns" says how many were left out) and the foreign keys from and to it.
    /// </summary>
    public static JObject Describe(DatabaseCatalog catalog, DbObject obj, int maxColumns = 300)
    {
        var json = new JObject { ["name"] = ThreePartName(catalog, obj), ["kind"] = KindName(obj.Kind) };
        if (obj.Description is not null) json["description"] = obj.Description;
        json["columns"] = new JArray(obj.Columns.Take(maxColumns).Select(Column));
        if (obj.Columns.Count > maxColumns) json["moreColumns"] = obj.Columns.Count - maxColumns;

        var keys = catalog.ForeignKeys
            .Where(k => Is(obj, k.FromSchema, k.FromTable) || Is(obj, k.ToSchema, k.ToTable))
            .Select(k => $"{k.FromSchema}.{k.FromTable} ({string.Join(", ", k.Columns.Select(c => c.From))}) -> " +
                         $"{k.ToSchema}.{k.ToTable} ({string.Join(", ", k.Columns.Select(c => c.To))})")
            .ToList();
        if (keys.Count > 0) json["foreignKeys"] = new JArray(keys);
        return json;
    }

    internal static string ThreePartName(DatabaseCatalog catalog, DbObject obj) => catalog.Name + "." + obj.Schema + "." + obj.Name;

    private static int Score(string typed, string compact, string candidate) =>
        Math.Max(Match(typed, candidate), compact == typed ? 0 : Match(compact, candidate));

    /// <summary>Every <see cref="NameMatcher"/> match has the typed letters in order in the name; checking that first, without allocating, skips most names at once.</summary>
    private static int Match(string typed, string candidate)
    {
        var c = 0;
        foreach (var ch in typed)
        {
            var upper = char.ToUpperInvariant(ch);
            while (c < candidate.Length && char.ToUpperInvariant(candidate[c]) != upper) c++;
            if (c++ == candidate.Length) return 0;
        }

        return NameMatcher.Score(typed, candidate);
    }

    private static bool Wants(string? kind, string candidateKind) =>
        string.IsNullOrEmpty(kind) || string.Equals(kind, candidateKind, StringComparison.OrdinalIgnoreCase);

    private static string KindName(ObjectKind kind) => kind switch
    {
        ObjectKind.Table => "table",
        ObjectKind.View => "view",
        ObjectKind.Synonym => "synonym",
        ObjectKind.Procedure => "procedure",
        _ => "function",
    };

    private static JObject Hit(string match, DatabaseCatalog catalog, DbObject? obj)
    {
        var json = new JObject
        {
            ["name"] = obj is null ? catalog.Name : ThreePartName(catalog, obj),
            ["database"] = catalog.Name,
            ["kind"] = obj is null ? "database" : KindName(obj.Kind),
        };
        if (obj?.Description is not null) json["description"] = obj.Description;
        json["match"] = match;
        return json;
    }

    /// <summary>What a <see cref="NameMatcher"/> score says: it scores its match class times 1000, less the name's length.</summary>
    private static string MatchName(int score) => ((score + 999) / 1000) switch
    {
        10 => "exact",
        9 => "prefix",
        8 => "initials",
        >= 5 => "word prefixes",
        4 => "substring",
        _ => "letters in order",
    };

    private static JObject Column(ColumnInfo column)
    {
        var json = new JObject { ["name"] = column.Name, ["type"] = column.Type, ["nullable"] = column.Nullable };
        if (column.PrimaryKey) json["primaryKey"] = true;
        if (column.Description is not null) json["description"] = column.Description;
        if (column.Classification is not null) json["classification"] = column.Classification.Summary;
        return json;
    }

    private static bool Is(DbObject obj, string schema, string name) =>
        string.Equals(obj.Schema, schema, StringComparison.OrdinalIgnoreCase) && string.Equals(obj.Name, name, StringComparison.OrdinalIgnoreCase);
}
