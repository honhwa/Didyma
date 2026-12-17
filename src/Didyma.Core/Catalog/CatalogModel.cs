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
public sealed record ColumnInfo(string Name, string Type, bool Nullable, bool Identity, bool PrimaryKey, bool Insertable = true);

/// <summary>A parameter of a procedure or function: @CustomerId INT, or @Total MONEY OUTPUT.</summary>
public sealed record ParameterInfo(string Name, string Type, bool Output);

/// <param name="RowCount">Rows by the partition statistics (cheap, approximate); null when unknown.</param>
/// <param name="Parameters">A procedure's or function's parameters in order; null for tables and views.</param>
public sealed record DbObject(string Schema, string Name, ObjectKind Kind, IReadOnlyList<ColumnInfo> Columns, long? RowCount = null,
    IReadOnlyList<ParameterInfo>? Parameters = null)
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
