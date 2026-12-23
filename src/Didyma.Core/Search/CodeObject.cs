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
/// sys.objects.object_id for modules and constraints; sys.triggers.object_id for both object-scoped
/// (DML) and database-scoped (DDL) triggers (a DDL trigger has no row of its own in sys.objects); for
/// a computed column, a synthetic id (its parent table's object_id, as a bigint, times 65536 plus the
/// column's column_id — column_id never reaches 65536, so this is unique and never overflows int) since
/// a computed column has no object_id of its own; for a job step, assigned by the loader from the
/// job's id and step id. A bigint throughout because object ids in a long-lived database exceed the
/// range plain int arithmetic (such as the computed-column formula) can multiply without overflowing.
/// </param>
/// <param name="Parent">The table for constraints, computed columns and columns; the job name for job steps; null for modules and triggers.</param>
/// <param name="Definition">The object's T-SQL text; null when encrypted or when the object has none (a plain column).</param>
public sealed record CodeObject(long ObjectId, string Database, string Schema, string Name, CodeKind Kind, string? Parent, string? Definition, DateTime Modified);
