using System;
using Didyma.Core.Completion;

namespace Didyma.Core.Search;

/// <summary>An indexed object as the script SQL Search shows and opens, and its place in SSMS's Object Explorer.</summary>
public static class CodeScript
{
    /// <summary>
    /// A module's code as SQL Server keeps it; a constraint or computed column as the ALTER TABLE that
    /// would add it; a job step's command under a comment naming its job. Null when there is no code:
    /// an encrypted module, or a table or column, whose script comes from the catalog.
    /// </summary>
    public static string? Create(CodeObject o)
    {
        if (o.Definition is not { } definition) return null;
        var (table, column) = SplitParent(o);
        var alter = $"ALTER TABLE {SqlIdentifier.Quote(o.Schema)}.{SqlIdentifier.Quote(table)}\n    ADD ";
        return o.Kind switch
        {
            CodeKind.CheckConstraint => $"{alter}CONSTRAINT {SqlIdentifier.Quote(o.Name)} CHECK {definition};",
            CodeKind.DefaultConstraint => $"{alter}CONSTRAINT {SqlIdentifier.Quote(o.Name)} DEFAULT {definition} FOR {SqlIdentifier.Quote(column)};",
            CodeKind.ComputedColumn => $"{alter}{SqlIdentifier.Quote(o.Name)} AS {definition};",
            CodeKind.JobStep => $"-- SQL Agent job: {OneLine(o.Parent)}\n-- Step: {OneLine(o.Name)}\n{definition}",
            _ => definition,
        };
    }

    /// <summary>The name of the table (or view) a column, computed column or constraint is on; "" for anything else.</summary>
    public static string TableOf(CodeObject o) => SplitParent(o).Table;

    /// <summary>
    /// The object's node in Object Explorer on the server whose own name is <paramref name="server"/>: the table for its
    /// columns and constraints. Null for triggers, whose table the index does not know, and job steps.
    /// </summary>
    public static string? Urn(string server, CodeObject o)
    {
        var (type, name) = o.Kind switch
        {
            CodeKind.View => ("View", o.Name),
            CodeKind.Procedure => ("StoredProcedure", o.Name),
            CodeKind.Function => ("UserDefinedFunction", o.Name),
            CodeKind.Table => ("Table", o.Name),
            CodeKind.Trigger or CodeKind.JobStep => ("", ""),
            _ => ("Table", TableOf(o)),
        };
        return type.Length == 0 ? null : $"Server[@Name='{Escape(server)}']/Database[@Name='{Escape(o.Database)}']/{type}[@Name='{Escape(name)}' and @Schema='{Escape(o.Schema)}']";
    }

    /// <summary>A column's parent is "schema.table", a default's "table.column", a check's and a computed column's the table alone.</summary>
    private static (string Table, string Column) SplitParent(CodeObject o)
    {
        var parent = o.Parent ?? "";
        switch (o.Kind)
        {
            case CodeKind.Column:
                return (parent.StartsWith(o.Schema + ".", StringComparison.Ordinal) ? parent.Substring(o.Schema.Length + 1) : parent, o.Name);
            case CodeKind.DefaultConstraint when parent.LastIndexOf('.') >= 0:
                var dot = parent.LastIndexOf('.');
                return (parent.Substring(0, dot), parent.Substring(dot + 1));
            case CodeKind.CheckConstraint or CodeKind.ComputedColumn or CodeKind.DefaultConstraint:
                return (parent, "");
            default:
                return ("", "");
        }
    }

    // A job's name may hold a line break, and what follows it would leave the comment.
    private static string OneLine(string? text) => (text ?? "").Replace('\r', ' ').Replace('\n', ' ');

    private static string Escape(string text) => text.Replace("'", "''");
}
