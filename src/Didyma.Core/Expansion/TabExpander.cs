using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Didyma.Core.Catalog;
using Didyma.Core.Completion;
using Didyma.Core.Parsing;

namespace Didyma.Core.Expansion;

/// <summary>
/// Replace [Start, Start+Length) with NewText, then select [SelectionStart, +SelectionLength) in
/// the new text. Hint says in a few words what Tab will do, for the hint shown before it is pressed.
/// Fields, for a snippet that has them, are where they sit in the text after the edit, and Finish
/// is where the caret goes when the user is done with them.
/// </summary>
public sealed record TextEdit(int Start, int Length, string NewText, int SelectionStart, int SelectionLength = 0, string Hint = "",
    IReadOnlyList<Snippets.SnippetField>? Fields = null, int Finish = -1);

/// <summary>
/// What Tab does when no completion list is open: a select-list <c>*</c> (or <c>alias.*</c>) at the
/// caret becomes its column list, a bare <c>INSERT INTO table</c> becomes a column and VALUES
/// template, and a snippet name becomes its body. Null when none applies, so the host types an
/// ordinary tab.
/// </summary>
public static class TabExpander
{
    /// <summary>Lists up to this many columns stay on the star's line.</summary>
    private const int OneLineColumns = 3;

    /// <param name="variables">Values for a snippet's $DATE$, $USER$, $SERVER$, $DB$ and the like.</param>
    public static TextEdit? TryExpand(string text, int caret, ICatalogSource catalog, string? windowDatabase, IEnumerable<Snippets.Snippet>? snippets = null, TabOptions? options = null,
        IReadOnlyDictionary<string, string>? variables = null)
    {
        var tokens = SqlTokenizer.Tokenize(text);
        var currentDb = ContextAnalyzer.Analyze(text, caret).UseDatabase ?? windowDatabase;
        options ??= TabOptions.Default;
        return (options.Star ? ExpandStar(text, tokens, caret, catalog, currentDb) : null)
               ?? (options.Insert ? ExpandInsert(text, tokens, caret, catalog, currentDb) : null)
               ?? (options.Insert ? ExpandUpdate(text, tokens, caret, catalog, currentDb) : null)
               ?? (options.Exec ? ExpandExec(text, tokens, caret, catalog, currentDb) : null)
               ?? (snippets is null || !options.Snippets ? null : ExpandSnippet(text, caret, snippets, variables));
    }

    /// <summary>A snippet whose name is the word just before the caret; the body keeps the word's line indent.</summary>
    private static TextEdit? ExpandSnippet(string text, int caret, IEnumerable<Snippets.Snippet> snippets, IReadOnlyDictionary<string, string>? variables)
    {
        static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';
        if (caret < text.Length && IsWordChar(text[caret])) return null;
        var start = caret;
        while (start > 0 && IsWordChar(text[start - 1])) start--;
        if (caret - start < 2 || (start > 0 && !(char.IsWhiteSpace(text[start - 1]) || text[start - 1] is '(' or ';' or ','))) return null;

        var word = text.Substring(start, caret - start);
        var snippet = snippets.FirstOrDefault(s => string.Equals(s.Name, word, StringComparison.OrdinalIgnoreCase));
        if (snippet is null) return null;

        var rendered = snippet.RenderFields(LineIndent(text, start), NewLine(text), variables);
        var hint = string.IsNullOrEmpty(snippet.Description) ? $"snippet {snippet.Name}" : snippet.Description;
        // With fields, Tab first selects the first of them; the caret reaches $cursor$ at the end.
        var fields = rendered.Fields.Select(f => f with { Start = start + f.Start }).ToList();
        return fields.Count == 0
            ? new TextEdit(start, caret - start, rendered.Text, start + rendered.Cursor, 0, hint)
            : new TextEdit(start, caret - start, rendered.Text, fields[0].Start, fields[0].Length, hint, fields, start + rendered.Cursor);
    }

    /// <summary>The line indent and line ending a snippet inserted at <paramref name="position"/> should use.</summary>
    public static (string Indent, string NewLine) LayoutAt(string text, int position) => (LineIndent(text, position), NewLine(text));

    private static TextEdit? ExpandStar(string text, IReadOnlyList<Token> tokens, int caret, ICatalogSource catalog, string? currentDb)
    {
        var sig = tokens.Where(t => !t.IsTrivia).ToList();
        var s = sig.FindIndex(t => t.Kind == TokenKind.Operator && t.Text == "*" && (t.End == caret || t.Start == caret));
        if (s < 0) return null;
        var star = sig[s];
        var previous = s > 0 ? sig[s - 1] : null;

        string? qualifier = null;
        var start = star.Start;
        if (previous?.Kind == TokenKind.Dot && s >= 2 && sig[s - 2].IsName)
        {
            qualifier = sig[s - 2].Name;
            start = sig[s - 2].Start;
        }
        else if (!IsSelectListStart(text, sig, s - 1, star.Start))
        {
            return null;
        }

        var script = ScriptCatalog.Build(text, star.Start, catalog, currentDb).Database;
        var tables = ScopeResolver.Resolve(ContextAnalyzer.TablesOfQueryAt(text, star.Start), catalog, currentDb, script);
        if (qualifier is not null)
        {
            tables = tables.Where(t => string.Equals(t.Qualifier, qualifier, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        if (tables.Count == 0 || tables.Any(t => t.Object.Columns.Count == 0)) return null;

        var prefixed = qualifier is not null || tables.Count > 1 || tables[0].Qualifier != tables[0].Object.Name;
        var columns = tables
            .SelectMany(t => t.Object.Columns.Select(c =>
                (prefixed ? SqlIdentifier.Quote(t.Qualifier) + "." : "") + SqlIdentifier.Quote(c.Name)))
            .ToList();

        var list = ColumnList(text, start, columns);
        return new TextEdit(start, star.End - start, list, start + list.Length, 0, $"write the {columns.Count} columns");
    }

    /// <summary>A few columns on one line; more one per line, aligned under the first at <paramref name="start"/>.</summary>
    internal static string ColumnList(string text, int start, IReadOnlyList<string> columns) =>
        string.Join(columns.Count <= OneLineColumns ? ", " : "," + NewLine(text) + IndentTo(text, start), columns);

    /// <summary>A star right after SELECT, DISTINCT, ALL, a select-list comma, or TOP (n).</summary>
    private static bool IsSelectListStart(string text, List<Token> sig, int index, int starStart)
    {
        if (index < 0) return false;
        var t = sig[index];
        if (t.IsKeyword("SELECT") || t.IsKeyword("DISTINCT") || t.IsKeyword("ALL")) return true;
        if (t.Kind == TokenKind.Number) return index > 0 && sig[index - 1].IsKeyword("TOP");
        if (t.Kind == TokenKind.CloseParen)
        {
            var open = sig.FindLastIndex(index, x => x.Kind == TokenKind.OpenParen);
            return open > 0 && sig[open - 1].IsKeyword("TOP");
        }

        // A comma continues a select list when the nearest list keyword is SELECT.
        return t.Kind == TokenKind.Comma && ContextAnalyzer.Analyze(text, starStart).Clause == ClauseKind.Column;
    }

    private static TextEdit? ExpandInsert(string text, IReadOnlyList<Token> tokens, int caret, ICatalogSource catalog, string? currentDb)
    {
        // Only whitespace may lie between the table name and the caret.
        var sig = tokens.Where(t => !t.IsTrivia).ToList();
        var last = sig.FindLastIndex(t => t.End <= caret);
        if (last < 0 || !sig[last].IsName || text.Substring(sig[last].End, caret - sig[last].End).Trim().Length > 0) return null;
        if (last + 1 < sig.Count && sig[last + 1].Kind == TokenKind.OpenParen) return null; // a column list is already there

        var parts = new List<string> { sig[last].Name };
        var first = last;
        while (first >= 2 && sig[first - 1].Kind == TokenKind.Dot && sig[first - 2].IsName)
        {
            parts.Insert(0, sig[first - 2].Name);
            first -= 2;
        }

        var before = first - 1;
        if (before >= 0 && sig[before].IsKeyword("INTO")) before--;
        if (before < 0 || !sig[before].IsKeyword("INSERT") || parts.Count > 4) return null;

        string? Part(int fromRight) => parts.Count - 1 - fromRight >= 0 ? parts[parts.Count - 1 - fromRight] : null;
        var script = ScriptCatalog.Build(text, sig[first].Start, catalog, currentDb).Database;
        var target = ScopeResolver.Resolve(new TableRef(Part(3), Part(2), Part(1), parts[parts.Count - 1], null, sig[first].Start, sig[last].End), catalog, currentDb, script);
        var columns = target?.Object.Columns.Where(c => c.Insertable && !c.Identity).ToList();
        if (columns is null || columns.Count == 0) return null;

        var nl = NewLine(text);
        var indent = LineIndent(text, sig[before].Start);
        var body = indent + "    ";
        var values = columns.Select((c, i) => Placeholder(c) + (i < columns.Count - 1 ? "," : "")).ToList();
        var width = values.Max(v => v.Length);

        var sb = new StringBuilder();
        sb.Append(nl).Append(indent).Append('(').Append(nl);
        sb.Append(string.Join("," + nl, columns.Select(c => body + SqlIdentifier.Quote(c.Name)))).Append(nl);
        sb.Append(indent).Append(')').Append(nl).Append(indent).Append("VALUES").Append(nl).Append(indent).Append('(').Append(nl);
        var firstValue = sb.Length + body.Length;
        for (var i = 0; i < columns.Count; i++)
        {
            sb.Append(body).Append(values[i].PadRight(width)).Append("  -- ").Append(columns[i].Name).Append(' ').Append(columns[i].Type).Append(nl);
        }

        sb.Append(indent).Append(");");
        var start = sig[last].End;
        return new TextEdit(start, caret - start, sb.ToString(), start + firstValue, Placeholder(columns[0]).Length, $"INSERT template, {columns.Count} columns");
    }

    /// <summary>
    /// "EXEC dbo.GetOrders" + Tab: one named argument per parameter, each on its own line with its
    /// type, NULL selected in the first so typing replaces it; OUTPUT parameters get a variable.
    /// </summary>
    private static TextEdit? ExpandExec(string text, IReadOnlyList<Token> tokens, int caret, ICatalogSource catalog, string? currentDb)
    {
        var sig = tokens.Where(t => !t.IsTrivia).ToList();
        var last = sig.FindLastIndex(t => t.End <= caret);
        if (last < 0 || !sig[last].IsName || text.Substring(sig[last].End, caret - sig[last].End).Trim().Length > 0) return null;
        if (last + 1 < sig.Count && sig[last + 1].Start < LineEnd(text, caret) && sig[last + 1].Kind is not TokenKind.Semicolon) return null; // arguments already follow

        var parts = new List<string> { sig[last].Name };
        var first = last;
        while (first >= 2 && sig[first - 1].Kind == TokenKind.Dot && sig[first - 2].IsName)
        {
            parts.Insert(0, sig[first - 2].Name);
            first -= 2;
        }

        var exec = first - 1;
        if (exec >= 2 && sig[exec].Kind == TokenKind.Operator && sig[exec].Text == "=" && sig[exec - 1].Kind == TokenKind.Variable) exec -= 2;
        if (exec < 0 || !(sig[exec].IsKeyword("EXEC") || sig[exec].IsKeyword("EXECUTE"))) return null;

        var useDb = ContextAnalyzer.Analyze(text, caret).UseDatabase ?? currentDb;
        if (Completion.Routines.Find(parts, catalog, useDb, o => o.Kind == ObjectKind.Procedure) is not { Parameters: { Count: > 0 } parameters }) return null;

        var nl = NewLine(text);
        var body = LineIndent(text, sig[exec].Start) + "    ";
        var arguments = parameters.Select((p, i) => $"{p.Name} = {(p.Output ? p.Name + " OUTPUT" : "NULL")}{(i < parameters.Count - 1 ? "," : "")}").ToList();
        var width = arguments.Max(a => a.Length);
        var sb = new StringBuilder();
        for (var i = 0; i < parameters.Count; i++)
        {
            sb.Append(nl).Append(body).Append(arguments[i].PadRight(width)).Append("  -- ").Append(parameters[i].Type);
        }

        var start = sig[last].End;
        var firstValue = start + nl.Length + body.Length + parameters[0].Name.Length + 3;
        var selected = parameters[0].Output ? parameters[0].Name.Length + 7 : 4;
        return new TextEdit(start, caret - start, sb.ToString(), firstValue, selected,
            parameters.Count == 1 ? "write the parameter" : $"write the {parameters.Count} parameters");
    }

    /// <summary>
    /// "UPDATE dbo.Orders" + Tab: a SET line per updatable column, each set to itself so the
    /// statement changes nothing until edited, and a WHERE on the key left open, so it cannot run
    /// by accident; the caret waits after the key's "=".
    /// </summary>
    private static TextEdit? ExpandUpdate(string text, IReadOnlyList<Token> tokens, int caret, ICatalogSource catalog, string? currentDb)
    {
        var sig = tokens.Where(t => !t.IsTrivia).ToList();
        var last = sig.FindLastIndex(t => t.End <= caret);
        if (last < 0 || !sig[last].IsName || text.Substring(sig[last].End, caret - sig[last].End).Trim().Length > 0) return null;
        if (last + 1 < sig.Count && sig[last + 1].Start < LineEnd(text, caret) && sig[last + 1].Kind is not TokenKind.Semicolon) return null;

        var parts = new List<string> { sig[last].Name };
        var first = last;
        while (first >= 2 && sig[first - 1].Kind == TokenKind.Dot && sig[first - 2].IsName)
        {
            parts.Insert(0, sig[first - 2].Name);
            first -= 2;
        }

        var update = first - 1;
        if (update < 0 || !sig[update].IsKeyword("UPDATE") || parts.Count > 4) return null;
        if (last + 1 < sig.Count && sig[last + 1].IsKeyword("SET")) return null;

        string? Part(int fromRight) => parts.Count - 1 - fromRight >= 0 ? parts[parts.Count - 1 - fromRight] : null;
        var useDb = ContextAnalyzer.Analyze(text, caret).UseDatabase ?? currentDb;
        var script = ScriptCatalog.Build(text, sig[first].Start, catalog, useDb).Database;
        var target = ScopeResolver.Resolve(new TableRef(Part(3), Part(2), Part(1), parts[parts.Count - 1], null, sig[first].Start, sig[last].End), catalog, useDb, script);
        var columns = target?.Object.Columns.Where(c => c.Insertable && !c.Identity && !c.PrimaryKey).ToList();
        if (target is null || columns is null || columns.Count == 0) return null;
        var keys = target.Object.Columns.Where(c => c.PrimaryKey).ToList();

        var nl = NewLine(text);
        var indent = LineIndent(text, sig[update].Start);
        var width = columns.Max(c => SqlIdentifier.Quote(c.Name).Length);
        var sb = new StringBuilder();
        for (var i = 0; i < columns.Count; i++)
        {
            var name = SqlIdentifier.Quote(columns[i].Name);
            sb.Append(nl).Append(indent).Append(i == 0 ? "SET " : "    ").Append(name.PadRight(width)).Append(" = ").Append(name).Append(i < columns.Count - 1 ? "," : "");
        }

        sb.Append(nl).Append(indent).Append("WHERE ");
        if (keys.Count > 0) sb.Append(string.Join(" AND ", keys.Select(k => SqlIdentifier.Quote(k.Name) + " = ")));
        var start = sig[last].End;
        var caretAt = keys.Count > 0 ? sb.ToString().IndexOf(" = ", sb.ToString().LastIndexOf("WHERE ", StringComparison.Ordinal), StringComparison.Ordinal) + 3 : sb.Length;
        return new TextEdit(start, caret - start, sb.ToString(), start + caretAt, 0, $"UPDATE template, {columns.Count} columns set to themselves");
    }

    private static int LineEnd(string text, int position)
    {
        var end = text.IndexOfAny(new[] { '\r', '\n' }, position);
        return end < 0 ? text.Length : end;
    }

    /// <summary>A value that type-checks: NULL where allowed, otherwise the type's natural empty value.</summary>
    private static string Placeholder(ColumnInfo column)
    {
        if (column.Nullable) return "NULL";
        var type = column.Type;
        var paren = type.IndexOf('(');
        switch (paren < 0 ? type : type.Substring(0, paren))
        {
            case "INT": case "BIGINT": case "SMALLINT": case "TINYINT": case "BIT":
            case "DECIMAL": case "NUMERIC": case "FLOAT": case "REAL": case "MONEY": case "SMALLMONEY":
                return "0";
            case "CHAR": case "VARCHAR": case "TEXT":
                return "''";
            case "NCHAR": case "NVARCHAR": case "NTEXT": case "SYSNAME": case "XML":
                return "N''";
            case "DATE": case "DATETIME": case "DATETIME2": case "SMALLDATETIME": case "DATETIMEOFFSET":
                return "GETDATE()";
            case "TIME":
                return "'00:00'";
            case "UNIQUEIDENTIFIER":
                return "NEWID()";
            case "BINARY": case "VARBINARY": case "IMAGE":
                return "0x";
            default:
                return "NULL";
        }
    }

    private static string NewLine(string text) => text.Contains("\r\n") ? "\r\n" : "\n";

    private static int LineStart(string text, int position) => position == 0 ? 0 : text.LastIndexOf('\n', position - 1) + 1;

    /// <summary>The leading whitespace of the line holding <paramref name="position"/>.</summary>
    private static string LineIndent(string text, int position)
    {
        var start = LineStart(text, position);
        var end = start;
        while (end < text.Length && (text[end] == ' ' || text[end] == '\t')) end++;
        return text.Substring(start, end - start);
    }

    /// <summary>Whitespace reaching the column of <paramref name="position"/>, keeping the line's tabs.</summary>
    private static string IndentTo(string text, int position)
    {
        var start = LineStart(text, position);
        return new string(text.Substring(start, position - start).Select(c => c == '\t' ? '\t' : ' ').ToArray());
    }
}
