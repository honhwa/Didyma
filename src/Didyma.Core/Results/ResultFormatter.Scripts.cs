using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Didyma.Core.Completion;

namespace Didyma.Core.Results;

public static partial class ResultFormatter
{
    /// <summary>"Id, Name, [Order Date]": the columns' names for a SELECT list, bracketed only where SQL needs it.</summary>
    public static string ColumnNames(ResultTable table) => string.Join(", ", UniqueNames(table.Columns).Select(SqlIdentifier.Quote));

    /// <summary>One "Name type" per line with the result's own types, for CREATE TABLE or DECLARE @t TABLE.</summary>
    public static string ColumnNamesAndTypes(ResultTable table) =>
        string.Join(",\r\n", UniqueNames(table.Columns).Select((name, c) => SqlIdentifier.Quote(name) + " " + ColumnType(table.Types[c])));

    /// <summary>
    /// One UPDATE per row: the first column is the key the WHERE matches on, every other column is SET
    /// to the row's value. The first column is the selection's leftmost one, or the one selected first
    /// when columns are picked with Ctrl+click.
    /// </summary>
    /// <exception cref="ArgumentException">Fewer than two columns: there would be nothing to set.</exception>
    public static string Updates(ResultTable table, string target)
    {
        if (table.Columns.Count < 2)
        {
            throw new ArgumentException("UPDATE statements need the key column first and at least one column to set: select two columns or more.");
        }

        var names = UniqueNames(table.Columns).Select(Bracketed).ToList();
        var sql = new StringBuilder();
        foreach (var row in table.Rows)
        {
            if (sql.Length > 0) sql.Append("\r\n");
            sql.Append("UPDATE ").Append(target).Append(" SET ");
            for (var c = 1; c < names.Count; c++)
            {
                if (c > 1) sql.Append(", ");
                sql.Append(names[c]).Append(" = ").Append(SqlLiteral(row[c], table.Types[c]));
            }

            sql.Append(" WHERE ").Append(Condition(names[0], row[0], table.Types[0])).Append(';');
        }

        return sql.ToString();
    }

    /// <summary>"WHERE [Id] IN (1, 2, 3)" over the first column's distinct values; a NULL adds "OR [Id] IS NULL".</summary>
    public static string WhereIn(ResultTable table)
    {
        var name = Bracketed(UniqueNames(table.Columns)[0]);
        var literals = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var hasNull = false;
        foreach (var row in table.Rows)
        {
            if (row[0] is null)
            {
                hasNull = true;
                continue;
            }

            var literal = SqlLiteral(row[0], table.Types[0]);
            if (seen.Add(literal)) literals.Add(literal);
        }

        var parts = new List<string>();
        if (literals.Count > 0) parts.Add(name + " IN (" + string.Join(", ", literals) + ")");
        if (hasNull) parts.Add(name + " IS NULL");
        return "WHERE " + string.Join(" OR ", parts);
    }

    /// <summary>"WHERE ([a] = 1 AND [b] = N'x')\r\n   OR (...)": one condition per distinct row, over all its columns.</summary>
    public static string WhereRows(ResultTable table)
    {
        var names = UniqueNames(table.Columns).Select(Bracketed).ToList();
        var conditions = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in table.Rows)
        {
            var condition = "(" + string.Join(" AND ", row.Select((value, c) => Condition(names[c], value, table.Types[c]))) + ")";
            if (seen.Add(condition)) conditions.Add(condition);
        }

        return "WHERE " + string.Join("\r\n   OR ", conditions);
    }

    private static string Condition(string column, string? value, string? sqlType) =>
        value is null ? column + " IS NULL" : column + " = " + SqlLiteral(value, sqlType);
}
