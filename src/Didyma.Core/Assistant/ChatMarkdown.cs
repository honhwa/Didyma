using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Didyma.Core.Assistant;

/// <summary>What a block of an assistant message is.</summary>
public enum MarkdownBlockKind
{
    Paragraph,
    Bullet,
    Numbered,
    Code,
}

/// <summary>One block of an assistant message.</summary>
/// <param name="Text">A paragraph's or item's text, line breaks and inline marks kept (see <see cref="ChatMarkdown.Inlines"/>); a code block's text as written.</param>
/// <param name="Number">A numbered item's number.</param>
public sealed record MarkdownBlock(MarkdownBlockKind Kind, string Text, int Number = 0);

/// <summary>A run of a block's text: plain, bold or code.</summary>
public sealed record MarkdownSpan(string Text, bool Bold, bool Code);

/// <summary>
/// The little Markdown the assistant's answers use: paragraphs with line breaks, - or * bullets, 1. or 1) items,
/// ``` fenced code, # headings (shown bold), **bold** and `code`. Anything else stays as written, and so does a mark
/// not closed yet, so a message can be drawn again as each piece of it streams in.
/// </summary>
public static class ChatMarkdown
{
    private static readonly Regex Bullet = new(@"^\s*[-*•]\s+(.*)$");
    private static readonly Regex Numbered = new(@"^\s*(\d{1,4})[.)]\s+(.*)$");
    private static readonly Regex Heading = new(@"^\s*#{1,6}\s+(.*)$");

    /// <summary>The blocks of <paramref name="text"/>, in order.</summary>
    public static IReadOnlyList<MarkdownBlock> Parse(string text)
    {
        var blocks = new List<MarkdownBlock>();
        var lines = text.Replace("\r\n", "\n").Split('\n');
        MarkdownBlock? open = null; // the paragraph or item later lines may continue
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.TrimStart().StartsWith("```"))
            {
                var code = new List<string>();
                while (++i < lines.Length && !lines[i].TrimStart().StartsWith("```")) code.Add(lines[i]);
                blocks.Add(new MarkdownBlock(MarkdownBlockKind.Code, string.Join("\n", code)));
                open = null;
                continue;
            }

            if (line.Trim().Length == 0)
            {
                open = null;
                continue;
            }

            var heading = Heading.Match(line);
            MarkdownBlock? block = null;
            if (Bullet.Match(line) is { Success: true } bullet) block = new MarkdownBlock(MarkdownBlockKind.Bullet, bullet.Groups[1].Value.Trim());
            else if (Numbered.Match(line) is { Success: true } item) block = new MarkdownBlock(MarkdownBlockKind.Numbered, item.Groups[2].Value.Trim(), int.Parse(item.Groups[1].Value, CultureInfo.InvariantCulture));
            else if (heading.Success) block = new MarkdownBlock(MarkdownBlockKind.Paragraph, "**" + heading.Groups[1].Value.Trim() + "**");

            // A plain line goes on with the paragraph before it, or with an item when it is indented under it.
            if (block is null && open is not null && (open.Kind == MarkdownBlockKind.Paragraph || char.IsWhiteSpace(line[0])))
            {
                blocks[blocks.Count - 1] = open = open with { Text = open.Text + "\n" + line.Trim() };
                continue;
            }

            blocks.Add(open = block ?? new MarkdownBlock(MarkdownBlockKind.Paragraph, line.Trim()));
            if (heading.Success) open = null; // a heading stands alone
        }

        return blocks;
    }

    /// <summary>The runs of a block's text: **bold** and `code` marked, anything unclosed left as written.</summary>
    public static IReadOnlyList<MarkdownSpan> Inlines(string text)
    {
        var spans = new List<MarkdownSpan>();
        var plain = 0; // where the plain text not yet added starts
        var i = 0;
        while (i < text.Length)
        {
            var (marker, code) = text[i] == '`' ? ("`", true) : string.CompareOrdinal(text, i, "**", 0, 2) == 0 ? ("**", false) : (null, false);
            var close = marker is null ? -1 : text.IndexOf(marker, i + marker.Length, StringComparison.Ordinal);
            if (marker is null || close <= i + marker.Length)
            {
                i += marker?.Length ?? 1;
                continue;
            }

            if (i > plain) spans.Add(new MarkdownSpan(text.Substring(plain, i - plain), false, false));
            spans.Add(new MarkdownSpan(text.Substring(i + marker.Length, close - i - marker.Length), !code, code));
            i = plain = close + marker.Length;
        }

        if (plain < text.Length) spans.Add(new MarkdownSpan(text.Substring(plain), false, false));
        return spans.Where(s => s.Text.Length > 0).ToList();
    }
}
