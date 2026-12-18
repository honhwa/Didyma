using System;

namespace Didyma.Core.Search;

/// <summary>The kind of a <see cref="CodeObject"/>. Ordinal values are used as the SQL "kind code" in <see cref="CodeIndexSql"/>.</summary>
public enum CodeKind
{
    Table,
    View,
    Procedure,
    Function,
    Trigger,
    CheckConstraint,
    DefaultConstraint,
    ComputedColumn,
    Column,
    JobStep,
}

/// <summary>One indexed piece of code or metadata: a module, a DDL trigger, a constraint, a computed column, a plain column or a job step.</summary>
/// <param name="ObjectId">
/// sys.objects.object_id for modules, triggers and constraints; for a computed column, a synthetic id
/// (the parent table's object_id times 1000 plus the column's column_id, since a computed column has
/// no object_id of its own); for a job step, assigned by the loader from the job's id and step id.
/// </param>
/// <param name="Parent">The table for constraints, computed columns and columns; the job name for job steps; null for modules and triggers.</param>
/// <param name="Definition">The object's T-SQL text; null when encrypted or when the object has none (a plain column).</param>
public sealed record CodeObject(int ObjectId, string Database, string Schema, string Name, CodeKind Kind, string? Parent, string? Definition, DateTime Modified);
