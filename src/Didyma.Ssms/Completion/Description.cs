using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Didyma.Core.Catalog;
using Didyma.Core.Completion;

namespace Didyma.Ssms.Completion;

/// <summary>
/// The panel beside a list item. For a table: its columns in a grid (key, name, type, IDENTITY /
/// NOT NULL) and its approximate row count. Built on the UI thread; theme colours only.
/// </summary>
internal static class Description
{
    private const int MaxColumns = 40;

    public static object? For(CompletionCandidate candidate)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (candidate.Documentation is { } documentation)
        {
            return DocumentationPanel(documentation);
        }

        if (candidate.Snippet is { } snippet)
        {
            return SnippetPanel(snippet);
        }

        if (candidate.Object is { IsRoutine: true } routine)
        {
            return RoutinePanel(routine);
        }

        if (candidate.Object is { } o && candidate.Kind != CandidateKind.Join)
        {
            return ObjectPanel(o);
        }

        var text = candidate.Kind == CandidateKind.Join ? candidate.InsertText
            : candidate.Detail is null ? null
            : $"{candidate.DisplayText}   {candidate.Detail}";
        return text is null ? null : Panel(Text(text));
    }

    private static UIElement ObjectPanel(DbObject o)
    {
        var panel = new StackPanel { MinWidth = 200 };
        var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 2) };
        header.Children.Add(Icon(o.Kind == ObjectKind.View ? KnownMonikers.View : KnownMonikers.Table));
        header.Children.Add(Text($"{o.Schema}.", dim: true));
        header.Children.Add(Text(o.Name, bold: true));
        header.Children.Add(Text($"  ({o.Kind})", dim: true));
        panel.Children.Add(header);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        foreach (var (column, row) in o.Columns.Take(MaxColumns).Select((c, i) => (c, i)))
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Place(grid, Icon(column.PrimaryKey ? KnownMonikers.Key : KnownMonikers.DatabaseColumn), row, 0);
            Place(grid, Text(column.Name, margin: new Thickness(1, 0, 10, 0)), row, 1);
            Place(grid, Text(column.Type, dim: true, margin: new Thickness(0, 0, 10, 0)), row, 2);
            var flags = column.Identity ? "IDENTITY" : column.Nullable ? "" : "NOT NULL";
            Place(grid, Text(flags, dim: true), row, 3);
        }

        panel.Children.Add(grid);
        if (o.Columns.Count > MaxColumns)
        {
            panel.Children.Add(Text($"… {o.Columns.Count - MaxColumns} more columns", dim: true));
        }
        else if (o.Columns.Count == 0 && o.IsTableLike)
        {
            panel.Children.Add(Text("Columns load when the table is first used.", dim: true));
        }

        if (o.RowCount is { } rows)
        {
            panel.Children.Add(Text($"Est. row count: {rows.ToString("N0", CultureInfo.CurrentCulture)}", dim: true, margin: new Thickness(0, 4, 0, 0)));
        }

        return Panel(panel);
    }

    /// <summary>What the snippet is, and the first lines it writes; ▌ marks where the caret lands.</summary>
    public static UIElement SnippetPanel(Didyma.Core.Snippets.Snippet snippet)
    {
        var panel = new StackPanel { MaxWidth = 420 };
        var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 2) };
        header.Children.Add(Icon(KnownMonikers.Snippet));
        header.Children.Add(Text(snippet.Name, bold: true));
        if (snippet.Category.Length > 0) header.Children.Add(Text($"  {snippet.Category}", dim: true));
        panel.Children.Add(header);
        if (snippet.Description.Length > 0)
        {
            var description = Text(snippet.Description, margin: new Thickness(0, 0, 0, 4));
            description.TextWrapping = TextWrapping.Wrap;
            panel.Children.Add(description);
        }

        var lines = snippet.Body.Replace("\r\n", "\n").Replace(Didyma.Core.Snippets.Snippet.CursorMarker, "▌").Split('\n');
        var code = Text(string.Join("\n", lines.Take(16)) + (lines.Length > 16 ? "\n…" : ""), dim: true);
        code.FontFamily = new System.Windows.Media.FontFamily("Consolas, Cascadia Mono, Courier New");
        panel.Children.Add(new Border
        {
            Child = code,
            Padding = new Thickness(6, 4, 6, 4),
            CornerRadius = new CornerRadius(3),
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x22, 0x8C, 0x7B, 0xFF)),
        });
        return Panel(panel);
    }

    /// <summary>A procedure or function: its name and each parameter with its type.</summary>
    private static UIElement RoutinePanel(DbObject routine)
    {
        var panel = new StackPanel { MinWidth = 200 };
        var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        header.Children.Add(Icon(routine.Kind == ObjectKind.Procedure ? KnownMonikers.StoredProcedure : KnownMonikers.TableFunction));
        header.Children.Add(Text($"{routine.Schema}.", dim: true));
        header.Children.Add(Text(routine.Name, bold: true));
        panel.Children.Add(header);
        var parameters = routine.Parameters ?? Array.Empty<ParameterInfo>();
        if (parameters.Count == 0) panel.Children.Add(Text("No parameters", dim: true));
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        foreach (var (p, row) in parameters.Select((p, i) => (p, i)))
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Place(grid, Text(p.Name, margin: new Thickness(0, 0, 10, 0)), row, 0);
            Place(grid, Text(p.Type, dim: true, margin: new Thickness(0, 0, 10, 0)), row, 1);
            Place(grid, Text(p.Output ? "OUTPUT" : "", dim: true), row, 2);
        }

        panel.Children.Add(grid);
        return Panel(panel);
    }

    /// <summary>A function's signature in code type, and under it what the function does.</summary>
    private static UIElement DocumentationPanel(string documentation)
    {
        var lines = documentation.Split(new[] { '\n' }, 2);
        var panel = new StackPanel { MaxWidth = 420 };
        var signature = Text(lines[0], bold: true, margin: new Thickness(0, 0, 0, 3));
        signature.FontFamily = new System.Windows.Media.FontFamily("Consolas, Cascadia Mono, Courier New");
        signature.TextWrapping = TextWrapping.Wrap;
        panel.Children.Add(signature);
        if (lines.Length > 1)
        {
            var text = Text(lines[1], dim: true);
            text.TextWrapping = TextWrapping.Wrap;
            panel.Children.Add(text);
        }

        return Panel(panel);
    }

    private static UIElement Panel(UIElement content) => new Border { Padding = new Thickness(2), Child = content };

    private static void Place(Grid grid, UIElement element, int row, int column)
    {
        Grid.SetRow(element, row);
        Grid.SetColumn(element, column);
        grid.Children.Add(element);
    }

    private static TextBlock Text(string text, bool dim = false, bool bold = false, Thickness margin = default)
    {
        var block = new TextBlock { Text = text, Margin = margin, Opacity = dim ? 0.7 : 1, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal };
        block.SetResourceReference(TextBlock.ForegroundProperty, EnvironmentColors.ToolTipTextBrushKey);
        return block;
    }

    private static CrispImage Icon(ImageMoniker moniker) =>
        new() { Moniker = moniker, Width = 13, Height = 13, Margin = new Thickness(0, 0, 3, 0) };
}
