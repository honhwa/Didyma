using System;
using System.Collections.Generic;
using System.Linq;
using Didyma.Core.Catalog;

namespace Didyma.Core.Completion;

/// <summary>A table of the batch, found in the catalog. Qualifier is how its columns are referenced: the alias, or else the name.</summary>
public sealed record ResolvedTable(string Qualifier, DbObject Object, DatabaseCatalog Database, string? Server);

public enum JoinSource
{
    ForeignKey,
    Naming,

    /// <summary>A column of the same name and kind of type on both sides: Barcode = Barcode.</summary>
    SameName,
}

/// <param name="Condition">ST.Barcode = S.Barcode, the joined table first.</param>
/// <param name="Column">The joined table's column, what the typed text is matched against.</param>
public sealed record JoinCondition(string Condition, string Column, JoinSource Source);

/// <param name="Condition">The ON condition, the new table's alias first: P.ProductId = PV.ProductId.</param>
public sealed record JoinSuggestion(DbObject Target, DatabaseCatalog Database, string? Server, string Alias, string Condition, JoinSource Source);

/// <summary>
/// Whole JOIN suggestions for the tables already in scope: from foreign keys in both directions
/// first, then, because many real databases declare none, from &lt;Table&gt;Id column naming.
/// </summary>
public static class JoinSuggester
{
    private const int MaxSuggestions = 60;

    public static IReadOnlyList<JoinSuggestion> Suggest(IReadOnlyList<ResolvedTable> scope, IEnumerable<string> usedAliases, bool byNaming = true, bool upperCaseAlias = true, AliasRules? rules = null)
    {
        var used = usedAliases.ToList();
        var inScope = new HashSet<DbObject>(scope.Select(s => s.Object));
        var seen = new HashSet<(DbObject, string)>();
        var suggestions = new List<JoinSuggestion>();

        void Add(ResolvedTable from, DbObject? target, IReadOnlyList<KeyColumnPair> pairs, JoinSource source)
        {
            // pairs: From = target column, To = scope column
            if (target is null || inScope.Contains(target) || !target.IsTableLike || suggestions.Count >= MaxSuggestions) return;
            if (!seen.Add((target, string.Join(",", pairs.Select(p => p.From + "=" + p.To).OrderBy(x => x, StringComparer.OrdinalIgnoreCase)).ToUpperInvariant()))) return;
            var alias = AliasGenerator.Create(target.Name, used, upperCaseAlias, rules, target.Schema);
            // A rule that gives no alias: the condition names the table itself.
            var qualifier = alias.Length == 0 ? SqlIdentifier.Quote(target.Name) : alias;
            var condition = string.Join(" AND ", pairs.Select(p =>
                $"{qualifier}.{SqlIdentifier.Quote(p.From)} = {SqlIdentifier.Quote(from.Qualifier)}.{SqlIdentifier.Quote(p.To)}"));
            suggestions.Add(new JoinSuggestion(target, from.Database, from.Server, alias, condition, source));
        }

        foreach (var s in scope)
        {
            foreach (var fk in s.Database.ForeignKeys)
            {
                if (Same(fk.FromSchema, fk.FromTable, s.Object))
                {
                    Add(s, s.Database.Find(fk.ToSchema, fk.ToTable), fk.Columns.Select(c => new KeyColumnPair(c.To, c.From)).ToList(), JoinSource.ForeignKey);
                }

                if (Same(fk.ToSchema, fk.ToTable, s.Object))
                {
                    Add(s, s.Database.Find(fk.FromSchema, fk.FromTable), fk.Columns, JoinSource.ForeignKey);
                }
            }
        }

        foreach (var s in byNaming ? scope : Array.Empty<ResolvedTable>())
        {
            // Outward: PV.ColorId → Color.ColorId, PV.CreatedUserId → [User].UserId.
            foreach (var column in s.Object.Columns)
            {
                var stem = IdStem(column.Name);
                if (stem is null || (column.PrimaryKey && string.Equals(stem, s.Object.Name, StringComparison.OrdinalIgnoreCase))) continue;
                var target = FindByStem(s.Database, stem);
                var key = target is null ? null : KeyColumn(target);
                if (key is not null)
                {
                    Add(s, target, new[] { new KeyColumnPair(key, column.Name) }, JoinSource.Naming);
                }
            }

            // Inward: OrderLine.ProductVariantId → PV.ProductVariantId.
            var ownKey = KeyColumn(s.Object);
            if (ownKey is null) continue;
            foreach (var other in s.Database.ObjectsWithColumn(s.Object.Name + "Id"))
            {
                Add(s, other, new[] { new KeyColumnPair(s.Object.Name + "Id", ownKey) }, JoinSource.Naming);
            }
        }

        return suggestions;
    }

    /// <summary>
    /// ON conditions between <paramref name="joined"/> and each table written before it: foreign
    /// keys, then &lt;Table&gt;Id naming, then columns of the same name and kind of type.
    /// </summary>
    public static IReadOnlyList<JoinCondition> Conditions(ResolvedTable joined, IReadOnlyList<ResolvedTable> earlier, bool byNaming = true)
    {
        var conditions = new List<JoinCondition>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string Q(string name) => SqlIdentifier.Quote(name);

        void Add(ResolvedTable other, IReadOnlyList<KeyColumnPair> pairs, JoinSource source)
        {
            // pairs: From = joined column, To = other column
            var condition = string.Join(" AND ", pairs.Select(p => $"{Q(joined.Qualifier)}.{Q(p.From)} = {Q(other.Qualifier)}.{Q(p.To)}"));
            if (seen.Add(condition)) conditions.Add(new JoinCondition(condition, pairs[0].From, source));
        }

        foreach (var other in earlier)
        {
            foreach (var fk in ReferenceEquals(joined.Database, other.Database) ? joined.Database.ForeignKeys : Array.Empty<ForeignKey>())
            {
                if (Same(fk.FromSchema, fk.FromTable, joined.Object) && Same(fk.ToSchema, fk.ToTable, other.Object)) Add(other, fk.Columns, JoinSource.ForeignKey);
                if (Same(fk.FromSchema, fk.FromTable, other.Object) && Same(fk.ToSchema, fk.ToTable, joined.Object))
                {
                    Add(other, fk.Columns.Select(c => new KeyColumnPair(c.To, c.From)).ToList(), JoinSource.ForeignKey);
                }
            }
        }

        if (!byNaming) return conditions;
        foreach (var other in earlier)
        {
            // joined.CreatedUserId = U.UserId, and P.ProductId = joined.ProductId.
            if (KeyColumn(other.Object) is { } otherKey)
            {
                foreach (var column in joined.Object.Columns.Where(c => Refers(c.Name, other.Object.Name)))
                {
                    Add(other, new[] { new KeyColumnPair(column.Name, otherKey) }, JoinSource.Naming);
                }
            }

            if (KeyColumn(joined.Object) is { } ownKey)
            {
                foreach (var column in other.Object.Columns.Where(c => Refers(c.Name, joined.Object.Name)))
                {
                    Add(other, new[] { new KeyColumnPair(ownKey, column.Name) }, JoinSource.Naming);
                }
            }
        }

        foreach (var other in earlier)
        {
            foreach (var column in joined.Object.Columns)
            {
                var match = other.Object.Columns.FirstOrDefault(c => string.Equals(c.Name, column.Name, StringComparison.OrdinalIgnoreCase));
                if (match is null || (column.Identity && match.Identity) || !Joinable(column) || TypeKind(column.Type) != TypeKind(match.Type)) continue;
                Add(other, new[] { new KeyColumnPair(column.Name, match.Name) }, JoinSource.SameName);
            }
        }

        return conditions;
    }

    /// <summary>"ProductId" or "CreatedUserId" refers to the table named Product or User, or Products or Users.</summary>
    private static bool Refers(string column, string table) =>
        IdStem(column) is { } stem && Singulars(table).Any(name =>
            string.Equals(stem, name, StringComparison.OrdinalIgnoreCase) ||
            (stem.Length > name.Length && stem.EndsWith(name, StringComparison.OrdinalIgnoreCase) && char.IsUpper(stem[stem.Length - name.Length])));

    /// <summary>The name as it is and without a plural ending: Channels gives Channel, Boxes gives Box.</summary>
    private static IEnumerable<string> Singulars(string table)
    {
        yield return table;
        if (table.EndsWith("es", StringComparison.OrdinalIgnoreCase) && table.Length > 3) yield return table.Substring(0, table.Length - 2);
        if (table.EndsWith("s", StringComparison.OrdinalIgnoreCase) && table.Length > 2) yield return table.Substring(0, table.Length - 1);
    }

    private static readonly string[] AuditPrefixes = { "Created", "Modified", "Updated", "Deleted", "Inserted", "Changed" };

    /// <summary>
    /// Worth offering as a join key: not a flag, a date or time, or a large value, and not an audit
    /// column such as CreatedUserId that every table has but that links nothing.
    /// </summary>
    private static bool Joinable(ColumnInfo column)
    {
        var type = TypeKind(column.Type);
        return !column.Type.ToUpperInvariant().Contains("(MAX)") &&
               type is not ("BIT" or "DATE" or "XML" or "TEXT" or "NTEXT" or "IMAGE" or "GEOGRAPHY" or "GEOMETRY" or "SQL_VARIANT") &&
               !AuditPrefixes.Any(p => column.Name.StartsWith(p, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The kind of a type, so NVARCHAR(21) joins VARCHAR(50) and INT joins BIGINT, but a number never joins text.</summary>
    private static string TypeKind(string type)
    {
        var name = type.Split('(')[0].Trim().ToUpperInvariant();
        return name switch
        {
            "CHAR" or "VARCHAR" or "NCHAR" or "NVARCHAR" or "SYSNAME" => "TEXT_",
            "TINYINT" or "SMALLINT" or "INT" or "BIGINT" or "DECIMAL" or "NUMERIC" => "NUMBER",
            "DATETIME" or "DATETIME2" or "SMALLDATETIME" or "DATETIMEOFFSET" or "TIME" or "DATE" => "DATE",
            _ => name,
        };
    }

    private static bool Same(string schema, string table, DbObject o) =>
        string.Equals(schema, o.Schema, StringComparison.OrdinalIgnoreCase) && string.Equals(table, o.Name, StringComparison.OrdinalIgnoreCase);

    /// <summary>"CreatedUserId" → "CreatedUser"; null for a column that is not an id reference.</summary>
    private static string? IdStem(string column) =>
        column.Length > 2 && column.EndsWith("Id", StringComparison.OrdinalIgnoreCase) ? column.Substring(0, column.Length - 2).TrimEnd('_') : null;

    /// <summary>The table named by the stem, or by its longest word-aligned ending (CreatedUser → User).</summary>
    private static DbObject? FindByStem(DatabaseCatalog database, string stem)
    {
        var words = Matching.NameWords.Split(stem);
        for (var skip = 0; skip < words.Count; skip++)
        {
            var name = string.Concat(words.Skip(skip));
            // Many databases name tables in the plural: ProductId finds Products.
            var match = new[] { name, name + "s", name + "es" }.Select(n => database.Find(null, n)).FirstOrDefault(m => m is not null && m.IsTableLike);
            if (match is not null) return match;
        }

        return null;
    }

    /// <summary>The column other tables reference this one by: &lt;Name&gt;Id, Id, or its single primary key column.</summary>
    private static string? KeyColumn(DbObject table)
    {
        var named = table.Columns.FirstOrDefault(c => string.Equals(c.Name, table.Name + "Id", StringComparison.OrdinalIgnoreCase))
                    ?? table.Columns.FirstOrDefault(c => string.Equals(c.Name, "Id", StringComparison.OrdinalIgnoreCase));
        if (named is not null) return named.Name;
        var keys = table.Columns.Where(c => c.PrimaryKey).ToList();
        return keys.Count == 1 ? keys[0].Name : null;
    }
}
