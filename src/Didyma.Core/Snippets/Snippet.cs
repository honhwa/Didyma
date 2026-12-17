using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace Didyma.Core.Snippets;

/// <summary>One place a field is written in an inserted snippet; occurrences with the same name change together.</summary>
public sealed record SnippetField(string Name, int Start, int Length);

/// <param name="Fields">In the order Tab visits them: by first appearance, every occurrence of each.</param>
public sealed record RenderedSnippet(string Text, int Cursor, IReadOnlyList<SnippetField> Fields);

/// <summary>
/// A template typed by its name and expanded with Tab, or picked from the completion list or the
/// library. In the body, <c>$cursor$</c> marks where the caret lands at the end, <c>$name$</c> or
/// <c>$name:default$</c> is a field to Tab through (the same name more than once changes together),
/// and <c>$DATE$</c>, <c>$TIME$</c>, <c>$USER$</c>, <c>$SERVER$</c> and <c>$DB$</c> are filled in.
/// Category groups it in the library; on disk it is the snippet's folder.
/// </summary>
public sealed record Snippet(string Name, string Description, string Body, string Category = "")
{
    public const string CursorMarker = "$cursor$";

    /// <summary>
    /// Reads a snippet file: the file name is the snippet name, an optional first line
    /// "-- description" describes it, and the rest is the body.
    /// </summary>
    public static Snippet Parse(string name, string content, string category = "")
    {
        content = content.Replace("\r\n", "\n");
        var description = "";
        if (content.StartsWith("--", StringComparison.Ordinal))
        {
            var end = content.IndexOf('\n');
            description = (end < 0 ? content : content.Substring(0, end)).Substring(2).Trim();
            content = end < 0 ? "" : content.Substring(end + 1);
        }

        return new Snippet(name, description, content.TrimEnd('\n'), category);
    }

    /// <summary>The file form <see cref="Parse"/> reads back.</summary>
    public string ToFileText() => $"-- {Description}\n{Body}\n";

    /// <summary>
    /// The body as it is inserted: every line after the first takes <paramref name="indent"/>,
    /// lines end with <paramref name="newline"/>, and Cursor is where <c>$cursor$</c> was (or the end).
    /// </summary>
    public (string Text, int Cursor) Render(string indent, string newline)
    {
        var rendered = RenderFields(indent, newline);
        return (rendered.Text, rendered.Cursor);
    }

    private static readonly Regex Marker = new(@"\$([A-Za-z_][A-Za-z0-9_]*)(?::([^$\r\n]*))?\$", RegexOptions.CultureInvariant);

    /// <summary>
    /// The body as it is inserted, with its fields and where the caret ends. Variables are filled
    /// from <paramref name="variables"/> (names matched without case); a field shows its default,
    /// or its name when it has none.
    /// </summary>
    public RenderedSnippet RenderFields(string indent, string newline, IReadOnlyDictionary<string, string>? variables = null)
    {
        var body = Body.Replace("\r\n", "\n").Replace("\n", newline + indent);
        var text = new StringBuilder(body.Length);
        var fields = new List<SnippetField>();
        var defaults = new Dictionary<string, string>(StringComparer.Ordinal);
        var cursor = -1;
        var at = 0;
        foreach (Match m in Marker.Matches(body))
        {
            text.Append(body, at, m.Index - at);
            at = m.Index + m.Length;
            var name = m.Groups[1].Value;
            if (name == "cursor")
            {
                cursor = text.Length;
                continue;
            }

            if (variables is not null && Lookup(variables, name) is { } value)
            {
                text.Append(value);
                continue;
            }

            // A later occurrence without a default repeats the first one's.
            if (m.Groups[2].Success) defaults[name] = m.Groups[2].Value;
            else if (!defaults.ContainsKey(name)) defaults[name] = name;
            var shown = m.Groups[2].Success ? m.Groups[2].Value : defaults[name];
            fields.Add(new SnippetField(name, text.Length, shown.Length));
            text.Append(shown);
        }

        text.Append(body, at, body.Length - at);

        // Tab visits the fields by the first appearance of their names.
        var order = new List<string>();
        foreach (var f in fields) if (!order.Contains(f.Name)) order.Add(f.Name);
        fields.Sort((a, b) => order.IndexOf(a.Name) != order.IndexOf(b.Name) ? order.IndexOf(a.Name).CompareTo(order.IndexOf(b.Name)) : a.Start.CompareTo(b.Start));
        return new RenderedSnippet(text.ToString(), cursor < 0 ? text.Length : cursor, fields);
    }

    private static string? Lookup(IReadOnlyDictionary<string, string> variables, string name)
    {
        foreach (var pair in variables)
        {
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)) return pair.Value;
        }

        return null;
    }
}
