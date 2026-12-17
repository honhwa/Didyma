using System.Collections.Generic;

namespace Didyma.Core.Parsing;

public enum ClauseKind
{
    /// <summary>No list makes sense here (an alias being typed, a literal, a keyword).</summary>
    None,

    /// <summary>A table, view or function goes here: after FROM, INTO, UPDATE, USING, a FROM-list comma.</summary>
    TableSource,

    /// <summary>After JOIN: a table source, best offered together with its ON condition.</summary>
    Join,

    /// <summary>An expression: select list, WHERE, ON, ORDER BY, SET, function arguments.</summary>
    Column,

    /// <summary>After USE: a database of this server.</summary>
    Database,

    /// <summary>Inside the parentheses of a table's WITH (...): NOLOCK, UPDLOCK and the other table hints.</summary>
    TableHint,

    /// <summary>A word after a table that already has its alias or hints: WITH (NOLOCK), WHERE, JOIN and the like.</summary>
    AfterTable,

    /// <summary>A data type: CAST(x AS |, CONVERT(|, DECLARE @x |, a column of CREATE TABLE or DECLARE @t TABLE.</summary>
    DataType,

    /// <summary>An @variable being typed where a value goes: the script's variables and the @@ globals.</summary>
    Variable,

    /// <summary>After EXEC or EXECUTE: a stored procedure.</summary>
    Procedure,

    /// <summary>Inside OPTION (...): the query hints.</summary>
    QueryHint,

    /// <summary>A value from a fixed list: SERVERPROPERTY('|') and the other property names, AT TIME ZONE '|', USE HINT ('|'), DBCC |.</summary>
    ValueList,
}

/// <param name="Name">The procedure's name as written: [database.][schema.]name.</param>
/// <param name="Argument">Which argument the caret is in, from 0.</param>
/// <param name="NamingParameter">An @name is being typed where a parameter name goes (not after "=").</param>
public sealed record ExecCall(IReadOnlyList<string> Name, int Argument, bool NamingParameter, int NameEnd);

/// <param name="Name">The word before the parenthesis: DATEADD, CAST, or also IN, VALUES; callers look it up.</param>
/// <param name="Argument">Which argument the caret is in, from 0.</param>
/// <param name="Start">Where the name starts in the text.</param>
public sealed record FunctionCall(string Name, int Argument, int Start);

/// <summary>A table named in the batch. Server, Database and Schema are null when not written; Position..End spans its name, AliasEnd ends its alias (-1 without one).</summary>
public sealed record TableRef(string? Server, string? Database, string? Schema, string Name, string? Alias, int Position, int End, int AliasEnd = -1);

/// <param name="Qualifiers">The parts before the last dot of the name at the caret, unbracketed ("" for a skipped part as in Db..T).</param>
/// <param name="Prefix">The unbracketed part being typed after the last dot.</param>
/// <param name="ReplaceStart">Where a committed item starts replacing (the opening bracket included).</param>
/// <param name="UseDatabase">The database of the last USE above the caret, if any.</param>
/// <param name="TablesInScope">The tables of the query or statement the caret is in, wherever in it they are written.</param>
/// <param name="AliasAllowed">A table written here may take an alias: FROM, JOIN, USING, APPLY, MERGE INTO; not INSERT INTO, UPDATE or DELETE FROM.</param>
/// <param name="OuterTables">The tables of the queries the caret's query is nested in, innermost first: what a correlated subquery can reach.</param>
/// <param name="Statement">SELECT, INSERT, UPDATE, DELETE or MERGE: the innermost query or statement the caret is in; null outside one.</param>
/// <param name="OnTable">In "JOIN t ON |" (or after AND/OR there): the table being joined.</param>
/// <param name="Compared">In "X.Col = |": the column on the other side, so matching columns can come first.</param>
/// <param name="Call">The parenthesis the caret is in, when a name comes before it.</param>
/// <param name="Exec">The EXEC statement the caret is in, after its procedure name.</param>
/// <param name="GroupBy">Right after GROUP BY: the select list's expressions that are not aggregates, to group by all of them at once.</param>
/// <param name="Values">Inside a row of INSERT ... VALUES: the target, its written column list if any, and which value the caret is on.</param>
/// <param name="ValueList">With <see cref="ClauseKind.ValueList"/>: which list, a key of <see cref="Functions.ValueLists"/>.</param>
public sealed record CaretContext(
    ClauseKind Clause,
    IReadOnlyList<string> Qualifiers,
    string Prefix,
    int ReplaceStart,
    int ReplaceLength,
    IReadOnlyList<TableRef> TablesInScope,
    string? UseDatabase,
    bool InsideStringOrComment,
    bool AliasAllowed = false,
    IReadOnlyList<TableRef>? OuterTables = null,
    string? Statement = null,
    TableRef? OnTable = null,
    ComparedColumn? Compared = null,
    FunctionCall? Call = null,
    ExecCall? Exec = null,
    IReadOnlyList<string>? GroupBy = null,
    ValuesRow? Values = null,
    string? ValueList = null);

/// <param name="Columns">The column list written after the table, or null when the INSERT names none (all columns, in table order).</param>
public sealed record ValuesRow(TableRef Target, IReadOnlyList<string>? Columns, int Argument);

/// <summary>A column written before a comparison: "S.Barcode =" gives Qualifier S, Name Barcode.</summary>
public sealed record ComparedColumn(string? Qualifier, string Name);
