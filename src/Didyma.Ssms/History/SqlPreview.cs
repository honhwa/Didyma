using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Microsoft.VisualStudio.PlatformUI;
using Didyma.Core.Functions;
using Didyma.Core.Parsing;

namespace Didyma.Ssms.History;

/// <summary>
/// A query shown read-only the way the query editor shows it: line numbers on the left and
/// keywords, strings, comments and functions in the editor's colours, light or dark. Text can be
/// selected and copied.
/// </summary>
internal sealed class SqlPreview : Border
{
    private const double LineHeight = 18;
    private const int MaxLines = 5000;

    private static readonly FontFamily Code = new("Cascadia Mono, Consolas, Courier New");

    private readonly TextBlock _numbers = new()
    {
        FontFamily = Code,
        FontSize = 13,
        LineHeight = LineHeight,
        LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
        TextAlignment = TextAlignment.Right,
        Margin = new Thickness(10, 6, 14, 6),
        Opacity = 0.55,
    };

    private readonly RichTextBox _code = new()
    {
        IsReadOnly = true,
        IsReadOnlyCaretVisible = false,
        BorderThickness = new Thickness(0),
        Background = Brushes.Transparent,
        Padding = new Thickness(0),
        Margin = new Thickness(0, 6, 12, 6),
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
    };

    public SqlPreview()
    {
        SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        _numbers.SetResourceReference(TextBlock.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        _code.SetResourceReference(Control.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(_numbers);
        Grid.SetColumn(_code, 1);
        grid.Children.Add(_code);
        Child = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = grid, Focusable = false };
    }

    public void Show(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var cut = lines.Length > MaxLines;
        if (cut) text = string.Join("\n", lines.Take(MaxLines));
        var shown = Math.Min(lines.Length, MaxLines);

        var numbers = new StringBuilder();
        for (var i = 1; i <= shown; i++) numbers.Append(i).Append('\n');
        if (cut) numbers.Append('\n');
        _numbers.Text = numbers.ToString().TrimEnd('\n');

        var palette = Palette.For(this);
        var paragraph = new Paragraph { Margin = new Thickness(0) };
        var tokens = SqlTokenizer.Tokenize(text.Replace("\r\n", "\n"));
        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            var next = i + 1 < tokens.Count ? tokens.Skip(i + 1).FirstOrDefault(x => !x.IsTrivia) : null;
            var brush = t.Kind switch
            {
                TokenKind.Keyword => next?.Kind == TokenKind.OpenParen && SqlFunctions.Find(t.Text) is not null ? palette.Function : palette.Keyword,
                TokenKind.String => palette.String,
                TokenKind.Comment => palette.Comment,
                TokenKind.Operator or TokenKind.Comma or TokenKind.OpenParen or TokenKind.CloseParen or TokenKind.Semicolon => palette.Operator,
                TokenKind.Identifier when next?.Kind == TokenKind.OpenParen && SqlFunctions.Find(t.Text) is not null => palette.Function,
                _ => null,
            };
            Append(paragraph, t.Text, brush);
        }

        if (cut) Append(paragraph, $"\n-- Preview shows the first {MaxLines:N0} of {lines.Length:N0} lines.", palette.Comment);

        // Wide enough for the longest line, so lines never wrap and the numbers stay beside them.
        var longest = text.Split('\n').Select(l => l.Replace("\t", "    ").Length).DefaultIfEmpty(0).Max();
        var width = Math.Max(200, longest * 8.0 + 40);
        _code.Document = new FlowDocument(paragraph)
        {
            FontFamily = Code,
            FontSize = 13,
            LineHeight = LineHeight,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            PagePadding = new Thickness(0),
            PageWidth = width,
        };
        _code.Width = width;
    }

    /// <summary>Adds text, turning each new line into a line break, coloured when <paramref name="brush"/> is set.</summary>
    private static void Append(Paragraph paragraph, string text, Brush? brush)
    {
        var parts = text.Split('\n');
        for (var i = 0; i < parts.Length; i++)
        {
            if (i > 0) paragraph.Inlines.Add(new LineBreak());
            if (parts[i].Length == 0) continue;
            var run = new Run(parts[i].Replace("\t", "    "));
            if (brush is not null) run.Foreground = brush;
            paragraph.Inlines.Add(run);
        }
    }

    /// <summary>The query editor's colours for the light or dark theme, picked from the window's background.</summary>
    private sealed record Palette(Brush Keyword, Brush String, Brush Comment, Brush Function, Brush Operator)
    {
        private static readonly Palette Light = new(Frozen(0x00, 0x00, 0xFF), Frozen(0xFF, 0x00, 0x00), Frozen(0x00, 0x80, 0x00), Frozen(0xFF, 0x00, 0xFF), Frozen(0x80, 0x80, 0x80));
        private static readonly Palette Dark = new(Frozen(0x56, 0x9C, 0xD6), Frozen(0xD6, 0x9D, 0x85), Frozen(0x57, 0xA6, 0x4A), Frozen(0xC5, 0x86, 0xC0), Frozen(0xB4, 0xB4, 0xB4));

        public static Palette For(FrameworkElement element) =>
            element.TryFindResource(EnvironmentColors.ToolWindowBackgroundColorKey) is Color c && (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) < 128 ? Dark : Light;

        private static Brush Frozen(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }
    }
}
