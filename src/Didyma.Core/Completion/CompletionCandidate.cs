using System.Collections.Generic;
using Didyma.Core.Catalog;
using Didyma.Core.Parsing;

namespace Didyma.Core.Completion;

public enum CandidateKind
{
    Join,
    Alias,
    Table,
    View,
    Synonym,
    Function,
    Procedure,
    Column,
    Database,
    LinkedServer,
    Schema,
    Snippet,
    Keyword,
    Hint,
    BuiltInFunction,
    DatePart,
    DataType,
    Variable,
    Value,
    Loading,
}

/// <param name="InsertText">Replaces the context's replace span when committed (a snippet is rendered by the host instead).</param>
/// <param name="FilterText">What typed text is matched against.</param>
/// <param name="Detail">Shown beside the item: schema, server, column type, snippet category.</param>
/// <param name="Object">The object behind a table-like item, for its column tooltip.</param>
/// <param name="Retrigger">Committing it leaves a qualifier ("Db.") whose members should open next.</param>
/// <param name="Priority">Order among equally good matches; lower first.</param>
/// <param name="Snippet">The snippet behind a snippet item, or the text of a function call with its caret position.</param>
/// <param name="Documentation">Shown beside a function: its signature on the first line, what it does on the next.</param>
/// <param name="Column">The column behind a column item, for its description and classification.</param>
public sealed record CompletionCandidate(
    string DisplayText,
    string InsertText,
    string FilterText,
    CandidateKind Kind,
    string? Detail,
    DbObject? Object,
    bool Retrigger,
    int Priority,
    Snippets.Snippet? Snippet = null,
    string? Documentation = null,
    ColumnInfo? Column = null);

public sealed record CompletionList(CaretContext Context, IReadOnlyList<CompletionCandidate> Items);
