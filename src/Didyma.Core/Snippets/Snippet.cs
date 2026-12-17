using System;

namespace Didyma.Core.Snippets;

/// <summary>
/// A template typed by its name and expanded with Tab, or picked from the completion list or the
/// library. In the body, <c>$cursor$</c> marks where the caret lands. Category groups it in the
/// library; on disk it is the snippet's folder.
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
        var text = Body.Replace("\r\n", "\n").Replace("\n", newline + indent);
        var cursor = text.IndexOf(CursorMarker, StringComparison.Ordinal);
        text = text.Replace(CursorMarker, "");
        return (text, cursor < 0 ? text.Length : cursor);
    }
}
