using System;
using System.Collections.Generic;
using System.Linq;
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
    /// given and with its spaces removed ("flight leg" → FlightLeg). Ties keep catalog order, so the
    /// current database (first) wins. <paramref name="kind"/>: database, table, view, synonym,
    /// procedure or function; null for any.
    /// </summary>
    public static IReadOnlyList<JObject> Find(IReadOnlyList<DatabaseCatalog> catalogs, string text, string? kind, int max = 10)
    {
        var typed = text.Trim();
        var compact = typed.Replace(" ", "");
        if (compact.Length == 0) return Array.Empty<JObject>();

        var hits = new List<(int Score, DatabaseCatalog Catalog, DbObject? Object)>();
        foreach (var catalog in catalogs)
        {
            if (Wants(kind, "database"))
            {
                var score = Score(typed, compact, catalog.Name);
                if (score > 0) hits.Add((score, catalog, null));
            }

            foreach (var obj in catalog.Objects)
            {
                if (!Wants(kind, KindName(obj.Kind))) continue;
                var score = Math.Max(Score(typed, compact, obj.Name), Score(typed, compact, obj.Schema + "." + obj.Name));
                if (score > 0) hits.Add((score, catalog, obj));
            }
        }

        // OrderByDescending is a stable sort.
        return hits.OrderByDescending(h => h.Score).Take(max).Select(h => Hit(h.Score, h.Catalog, h.Object)).ToList();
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

    private static JObject Hit(int score, DatabaseCatalog catalog, DbObject? obj)
    {
        var json = new JObject
        {
            ["name"] = obj is null ? catalog.Name : ThreePartName(catalog, obj),
            ["database"] = catalog.Name,
            ["kind"] = obj is null ? "database" : KindName(obj.Kind),
        };
        if (obj?.Description is not null) json["description"] = obj.Description;
        // NameMatcher scores its match class times 1000, less the name's length.
        json["match"] = ((score + 999) / 1000) switch
        {
            10 => "exact",
            9 => "prefix",
            8 => "initials",
            >= 5 => "word prefixes",
            4 => "substring",
            _ => "letters in order",
        };
        return json;
    }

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
