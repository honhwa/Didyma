using System;
using System.Collections.Generic;
using System.Linq;

namespace Didyma.Core.Catalog;

public enum ObjectKind
{
    Table,
    View,
    Synonym,
    Procedure,
    ScalarFunction,
    TableFunction,
}

/// <param name="Type">Display form, e.g. NVARCHAR(150), DECIMAL(18,2), INT.</param>
/// <param name="Insertable">False for computed, rowversion and GENERATED ALWAYS (temporal period) columns, which INSERT may not name.</param>
/// <param name="Description">Its MS_Description extended property, at most <see cref="CatalogText.MaxDescription"/> characters.</param>
public sealed record ColumnInfo(string Name, string Type, bool Nullable, bool Identity, bool PrimaryKey, bool Insertable = true,
    string? Description = null, Classification? Classification = null);

/// <summary>A column's sensitivity classification (SQL Server 2019 and later, Azure SQL); any part may be missing.</summary>
/// <param name="Rank">0 none, 10 low, 20 medium, 30 high, 40 critical, as sys.sensitivity_classifications has it.</param>
public sealed record Classification(string? Label, string? InformationType, int? Rank)
{
    public string? RankName => Rank switch
    {
        null => null,
        >= 40 => "Critical",
        >= 30 => "High",
        >= 20 => "Medium",
        >= 10 => "Low",
        _ => "None",
    };

    public bool IsHigh => Rank >= 30;

    /// <summary>Confidential · Contact Info · rank High</summary>
    public string Summary => string.Join(" · ", new[] { Label, InformationType, RankName is null ? null : "rank " + RankName }.Where(p => !string.IsNullOrEmpty(p)));
}

/// <summary>A parameter of a procedure or function: @CustomerId INT, or @Total MONEY OUTPUT.</summary>
public sealed record ParameterInfo(string Name, string Type, bool Output, string? Description = null);

public sealed record IndexColumn(string Name, bool Descending);

/// <summary>An index of a table or indexed view.</summary>
/// <param name="Type">As sys.indexes.type_desc has it: CLUSTERED, NONCLUSTERED, CLUSTERED COLUMNSTORE, XML…</param>
/// <param name="Keys">The key columns in key order; empty for a columnstore index.</param>
/// <param name="Included">INCLUDE columns, or a columnstore index's columns.</param>
/// <param name="Filter">A filtered index's WHERE, as the server keeps it: ([Status]=(0)).</param>
public sealed record IndexInfo(string Name, string Type, bool Unique, bool PrimaryKey, IReadOnlyList<IndexColumn> Keys,
    IReadOnlyList<string> Included, string? Filter = null)
{
    /// <summary>UNIQUE NONCLUSTERED (CustomerId, OrderDate DESC) INCLUDE (Total) WHERE ([Status]=(0))</summary>
    public string Definition
    {
        get
        {
            var columnstore = Type.EndsWith("COLUMNSTORE", StringComparison.Ordinal);
            var text = (Unique && !PrimaryKey ? "UNIQUE " : "") + Type + (PrimaryKey ? " PRIMARY KEY" : "");
            if (Keys.Count > 0) text += " (" + string.Join(", ", Keys.Select(k => k.Descending ? k.Name + " DESC" : k.Name)) + ")";
            // A clustered columnstore index holds every column; naming them says nothing.
            if (columnstore && Type.StartsWith("NONCLUSTERED", StringComparison.Ordinal)) text += " (" + string.Join(", ", Included) + ")";
            if (!columnstore && Included.Count > 0) text += " INCLUDE (" + string.Join(", ", Included) + ")";
            return Filter is null ? text : text + " WHERE " + Filter;
        }
    }
}

/// <param name="RowCount">Rows by the partition statistics (cheap, approximate); null when unknown.</param>
/// <param name="Parameters">A procedure's or function's parameters in order; null for tables and views.</param>
/// <param name="Owner">The object's owner if it has its own, else its schema's owner; null when not visible to the login.</param>
/// <param name="Description">Its MS_Description extended property, at most <see cref="CatalogText.MaxDescription"/> characters.</param>
public sealed record DbObject(string Schema, string Name, ObjectKind Kind, IReadOnlyList<ColumnInfo> Columns, long? RowCount = null,
    IReadOnlyList<ParameterInfo>? Parameters = null, string? Owner = null, string? Description = null)
{
    public bool IsRoutine => Kind is ObjectKind.Procedure or ObjectKind.ScalarFunction or ObjectKind.TableFunction;

    public bool IsTableLike => Kind is ObjectKind.Table or ObjectKind.View or ObjectKind.Synonym or ObjectKind.TableFunction;
}

public sealed record KeyColumnPair(string From, string To);

/// <summary>A foreign key declared on FromTable that references ToTable.</summary>
public sealed record ForeignKey(string FromSchema, string FromTable, string ToSchema, string ToTable, IReadOnlyList<KeyColumnPair> Columns);

/// <summary>One database's objects, with case-insensitive lookup by name.</summary>
public sealed class DatabaseCatalog
{
    private readonly Dictionary<string, List<DbObject>> _byName;
    private readonly Lazy<ILookup<string, DbObject>> _byColumn;

    public DatabaseCatalog(string name, IReadOnlyList<DbObject> objects, IReadOnlyList<ForeignKey> foreignKeys)
    {
        Name = name;
        Objects = objects;
        ForeignKeys = foreignKeys;
        _byName = objects
            .GroupBy(o => o.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        _byColumn = new Lazy<ILookup<string, DbObject>>(() => objects
            .SelectMany(o => o.Columns.Select(c => (c.Name, Object: o)))
            .ToLookup(x => x.Name, x => x.Object, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>Every object that has a column with this name.</summary>
    public IEnumerable<DbObject> ObjectsWithColumn(string column) => _byColumn.Value[column];

    public string Name { get; }

    public IReadOnlyList<DbObject> Objects { get; }

    public IReadOnlyList<ForeignKey> ForeignKeys { get; }

    /// <summary>The object with this name; without a schema, dbo wins over other schemas.</summary>
    public DbObject? Find(string? schema, string name)
    {
        if (!_byName.TryGetValue(name, out var matches))
        {
            return null;
        }

        if (!string.IsNullOrEmpty(schema))
        {
            return matches.FirstOrDefault(o => string.Equals(o.Schema, schema, StringComparison.OrdinalIgnoreCase));
        }

        return matches.FirstOrDefault(o => string.Equals(o.Schema, "dbo", StringComparison.OrdinalIgnoreCase)) ?? matches[0];
    }
}
