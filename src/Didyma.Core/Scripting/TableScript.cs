using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Didyma.Core.Catalog;
using Didyma.Core.Completion;

namespace Didyma.Core.Scripting;

/// <summary>
/// A CREATE TABLE written from the catalog Didyma has loaded: columns with their types, NULL or
/// NOT NULL, IDENTITY, the primary key and the foreign keys. Defaults, indexes and other
/// constraints are not in the catalog, which the script's header says.
/// </summary>
public static class TableScript
{
    public static string Create(DbObject table, IEnumerable<ForeignKey> foreignKeys, string newline = "\n")
    {
        string Q(string name) => SqlIdentifier.Quote(name);
        var full = $"{Q(table.Schema)}.{Q(table.Name)}";
        var lines = new List<string>();
        var width = table.Columns.Count == 0 ? 0 : table.Columns.Max(c => Q(c.Name).Length);
        foreach (var c in table.Columns)
        {
            // The catalog knows a computed or generated column only as not insertable, not its expression.
            var generated = !c.Insertable && c.Type is not ("TIMESTAMP" or "ROWVERSION");
            lines.Add($"    {Q(c.Name).PadRight(width)} {c.Type}{(c.Identity ? " IDENTITY(1, 1)" : "")}{(c.Nullable ? " NULL" : " NOT NULL")}{(generated ? " /* computed or generated */" : "")}");
        }

        var keys = table.Columns.Where(c => c.PrimaryKey).Select(c => Q(c.Name)).ToList();
        if (keys.Count > 0) lines.Add($"    CONSTRAINT {Q("PK_" + table.Name)} PRIMARY KEY ({string.Join(", ", keys)})");
        foreach (var fk in foreignKeys.Where(f => Eq(f.FromSchema, table.Schema) && Eq(f.FromTable, table.Name)))
        {
            lines.Add($"    CONSTRAINT {Q($"FK_{table.Name}_{fk.ToTable}")} FOREIGN KEY ({string.Join(", ", fk.Columns.Select(p => Q(p.From)))}) " +
                      $"REFERENCES {Q(fk.ToSchema)}.{Q(fk.ToTable)} ({string.Join(", ", fk.Columns.Select(p => Q(p.To)))})");
        }

        var sb = new StringBuilder();
        sb.Append("-- ").Append(full).Append(", from Didyma's catalog: defaults, indexes, check constraints and identity seeds are not included.").Append(newline);
        sb.Append("CREATE TABLE ").Append(full).Append(newline).Append('(').Append(newline);
        sb.Append(string.Join("," + newline, lines)).Append(newline).Append(");").Append(newline);
        return sb.ToString();
    }

    private static bool Eq(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
