using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.SqlServer.Management.UI.Grid;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using Didyma.Core.Results;
using ScrollableControl = System.Windows.Forms.ScrollableControl;
using TabPage = System.Windows.Forms.TabPage;

namespace Didyma.Ssms.ResultsGrid;

/// <summary>
/// Find in Results: a box at the top right of the Results page that searches every grid on the
/// page (text or regex, match case, whole word). The search runs off the UI thread and starts over
/// as you type; the first hit at or after the current cell is selected as soon as it is found.
/// Enter / Shift+Enter (or F3 / Shift+F3) step through the hits, Esc goes back to the grid.
/// Like the Pocket, it closes when it loses focus, so it never floats over another window.
/// </summary>
internal sealed class GridFindWindow : Window
{
    // Typing a word fires a search per letter; only the one the user pauses on runs.
    private const int SettleMilliseconds = 150;

    private static GridFindWindow? s_open;
    // Kept between openings, like the editor's own Find.
    private static string s_text = "";
    private static bool s_matchCase, s_wholeWord, s_regex;

    private readonly JoinableTaskFactory _jtf;
    private readonly List<(GridControl Grid, int[] UiColumns)> _grids = new();
    private readonly List<SearchGrid> _sources = new();
    private readonly TextBox _box = new() { BorderThickness = new Thickness(0), Padding = new Thickness(4, 2, 4, 2), MinWidth = 150, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly TextBlock _status = new() { Margin = new Thickness(8, 0, 6, 0), Opacity = 0.75, MinWidth = 70, VerticalAlignment = VerticalAlignment.Center };
    private readonly Dictionary<Key, Action> _toggles = new();
    private IReadOnlyList<CellHit> _hits = Array.Empty<CellHit>();
    private bool _capped;
    private bool _done;
    private int _current = -1;
    private CellHit _start;
    private CellHit? _shown;
    private CancellationTokenSource? _search;

    /// <summary>Opens Find for the Results page of <paramref name="grid"/>, starting at its current cell.</summary>
    public static void Open(GridControl grid, JoinableTaskFactory jtf)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        s_open?.Close();
        if (ResultsGridIntegration.PageOf(grid) is not { } page) return;
        try
        {
            var window = s_open = new GridFindWindow(grid, page, jtf);
            window.Closed += (_, _) =>
            {
                if (s_open == window) s_open = null;
            };
            window.Show();
            window.Activate();
            window._box.Focus();
            window._box.SelectAll();
        }
        catch (Exception ex)
        {
            Log.Error("Find in Results could not open.", ex);
            s_open = null;
        }
    }

    private GridFindWindow(GridControl origin, TabPage page, JoinableTaskFactory jtf)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _jtf = jtf;

        // Top to bottom, as the page shows them; the columns of each in display order.
        foreach (var grid in ResultsGridIntegration.Grids(page).OrderBy(g => page.PointToClient(g.PointToScreen(System.Drawing.Point.Empty)).Y))
        {
            var ui = Enumerable.Range(0, grid.ColumnsNumber).Where(x => grid.GetStorageColumnIndexByUIIndex(x) > 0).ToArray();
            var storage = grid.GridStorage;
            _grids.Add((grid, ui));
            _sources.Add(new SearchGrid(storage.NumRows(), ui.Select(grid.GetStorageColumnIndexByUIIndex).ToArray(), storage.GetCellDataAsString));
            grid.Disposed += OnGridGone;
        }

        var originIndex = Math.Max(0, _grids.FindIndex(g => g.Grid == origin));
        origin.GetCurrentCell(out var row, out var column);
        _start = new CellHit(originIndex, Math.Max(0, row), Math.Max(0, Array.IndexOf(_grids[originIndex].UiColumns, column)));

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.Height;
        Width = 480;
        Title = "Didyma Find in Results";
        new WindowInteropHelper(this).Owner = System.Diagnostics.Process.GetCurrentProcess().MainWindowHandle;
        Content = Build();
        PlaceAt(page);

        _box.Text = s_text;
        _box.TextChanged += (_, _) =>
        {
            s_text = _box.Text;
            Search();
        };
        PreviewKeyDown += OnKey;
        Deactivated += (_, _) =>
        {
            if (IsVisible) Close();
        };
        Closed += (_, _) =>
        {
            _search?.Cancel();
            foreach (var (grid, _) in _grids) grid.Disposed -= OnGridGone;
        };
        Search();
    }

    private UIElement Build()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _box.SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        _box.SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);

        var mark = Brand.Mark(14);
        mark.Margin = new Thickness(0, 0, 6, 0);
        mark.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(mark, Dock.Left);

        var tools = new StackPanel { Orientation = Orientation.Horizontal };
        tools.Children.Add(Toggle("Aa", "Match case (Alt+C)", Key.C, () => s_matchCase, v => s_matchCase = v));
        tools.Children.Add(Toggle("ab", "Match whole word (Alt+W)", Key.W, () => s_wholeWord, v => s_wholeWord = v));
        tools.Children.Add(Toggle(".*", "Use regular expressions (Alt+E)", Key.E, () => s_regex, v => s_regex = v));
        tools.Children.Add(_status);
        tools.Children.Add(Button("↑", "Previous (Shift+Enter)", () => Step(-1)));
        tools.Children.Add(Button("↓", "Next (Enter)", () => Step(1)));
        tools.Children.Add(Button("✕", "Close (Esc)", Close));
        DockPanel.SetDock(tools, Dock.Right);

        var row = new DockPanel { Margin = new Thickness(8, 6, 6, 6) };
        row.Children.Add(mark);
        row.Children.Add(tools);
        row.Children.Add(_box);

        var layout = new DockPanel();
        var stripe = new Border { Height = 2, Background = Brand.Stripe, CornerRadius = new CornerRadius(6, 6, 0, 0) };
        DockPanel.SetDock(stripe, Dock.Top);
        layout.Children.Add(stripe);
        layout.Children.Add(row);

        var chrome = new Border
        {
            Child = layout,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 10, 10),
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 12, ShadowDepth = 2, Opacity = 0.35 },
        };
        chrome.SetResourceReference(Border.BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        chrome.SetResourceReference(Border.BorderBrushProperty, EnvironmentColors.ToolWindowBorderBrushKey);
        chrome.SetResourceReference(TextElement.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        chrome.SetResourceReference(TextElement.FontFamilyProperty, VsFonts.EnvironmentFontFamilyKey);
        chrome.SetResourceReference(TextElement.FontSizeProperty, VsFonts.EnvironmentFontSizeKey);
        return chrome;
    }

    private static Border Chip(string text, string tip) => new()
    {
        Child = new TextBlock { Text = text, Margin = new Thickness(5, 1, 5, 1), VerticalAlignment = VerticalAlignment.Center },
        CornerRadius = new CornerRadius(3),
        Margin = new Thickness(2, 0, 0, 0),
        Background = Brushes.Transparent,
        Cursor = Cursors.Hand,
        ToolTip = tip,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private Border Button(string text, string tip, Action click)
    {
        var chip = Chip(text, tip);
        chip.MouseLeftButtonDown += (_, e) =>
        {
            click();
            e.Handled = true;
        };
        return chip;
    }

    private Border Toggle(string text, string tip, Key key, Func<bool> get, Action<bool> set)
    {
        var chip = Chip(text, tip);
        void Paint() => chip.Background = get() ? Brand.SelectionBrush : Brushes.Transparent;
        _toggles[key] = () =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            set(!get());
            Paint();
            Search();
        };
        chip.MouseLeftButtonDown += (_, e) =>
        {
            _toggles[key]();
            _box.Focus();
            e.Handled = true;
        };
        Paint();
        return chip;
    }

    /// <summary>At the top right of the Results page, clear of the grid's vertical scroll bar.</summary>
    private void PlaceAt(TabPage page)
    {
        var scale = page.DeviceDpi / 96.0;
        var corner = page.PointToScreen(new System.Drawing.Point(page.ClientSize.Width, 0));
        Left = corner.X / scale - Width - 12;
        Top = corner.Y / scale + 2;
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var modifiers = Keyboard.Modifiers;
        if (modifiers == ModifierKeys.Alt && _toggles.TryGetValue(key, out var toggle))
        {
            toggle();
        }
        else if (key is Key.Enter or Key.F3)
        {
            Step((modifiers & ModifierKeys.Shift) != 0 ? -1 : 1);
        }
        else if (key == Key.Escape)
        {
            var grid = _grids.Count == 0 ? null : _grids[(_shown ?? _start).Grid].Grid;
            Close();
            if (grid is { IsDisposed: false }) grid.Focus(); // Ctrl+C and the arrow keys go on from the hit
        }
        else if (key == Key.F && modifiers == ModifierKeys.Control)
        {
            _box.SelectAll();
        }
        else
        {
            return;
        }

        e.Handled = true;
    }

    private void Search()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _search?.Cancel();
        _hits = Array.Empty<CellHit>();
        _current = -1;
        _capped = false;
        _done = false;
        _shown = null;
        if (_box.Text.Length == 0)
        {
            Status("");
            return;
        }

        CellMatcher matcher;
        try
        {
            matcher = new CellMatcher(_box.Text, s_matchCase, s_wholeWord, s_regex);
        }
        catch (ArgumentException ex)
        {
            Status("Invalid regex", ex.Message);
            return;
        }

        var cancellation = _search = new CancellationTokenSource();
        var start = _start;
        Status("Searching…");
        // Created here, on the UI thread, so its reports come back to it.
        var progress = new Progress<SearchProgress>(p =>
        {
            if (!cancellation.IsCancellationRequested && !_done) OnProgress(p);
        });
#pragma warning disable VSSDK007 // fire and forget: a newer search cancels it, and failures are logged
        _ = _jtf.RunAsync(async () =>
        {
            try
            {
                await Task.Delay(SettleMilliseconds, cancellation.Token);
                var (hits, capped) = await Task.Run(() => CellSearch.Find(_sources, matcher, start, progress, cancellation.Token), cancellation.Token);
                await _jtf.SwitchToMainThreadAsync(cancellation.Token);
                OnDone(hits, capped, start);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                ResultsGridIntegration.Report(ex);
            }
        });
#pragma warning restore VSSDK007
    }

    private void OnProgress(SearchProgress progress)
    {
        if (_shown is null && progress.FirstFromStart is { } first) Show(first);
        Status($"Searching… {progress.Hits.ToString("N0", CultureInfo.InvariantCulture)} found, {progress.Done.ToString("P0", CultureInfo.InvariantCulture)}");
    }

    private void OnDone(IReadOnlyList<CellHit> hits, bool capped, CellHit start)
    {
        _done = true;
        _hits = hits;
        _capped = capped;
        if (hits.Count == 0)
        {
            Status("No results");
            return;
        }

        // The hit already shown while searching, else the first at or after the start cell, else wrap around.
        var target = _shown ?? start;
        var index = 0;
        while (index < hits.Count && hits[index].CompareTo(target) < 0) index++;
        _current = index == hits.Count ? 0 : index;
        Show(hits[_current]);
        ShowCount();
    }

    private void Step(int delta)
    {
        if (_hits.Count == 0) return;
        _current = (_current + delta + _hits.Count) % _hits.Count;
        Show(_hits[_current]);
        ShowCount();
    }

    private void ShowCount() => Status(
        $"{(_current + 1).ToString("N0", CultureInfo.InvariantCulture)} of {_hits.Count.ToString("N0", CultureInfo.InvariantCulture)}{(_capped ? "+" : "")}",
        _capped ? $"Only the first {CellSearch.MaxHits.ToString("N0", CultureInfo.InvariantCulture)} matches are listed." : null);

    private void Status(string text, string? tip = null)
    {
        _status.Text = text;
        _status.ToolTip = tip;
    }

    /// <summary>Selects the hit's cell and scrolls it into view; later searches start from it.</summary>
    private void Show(CellHit hit)
    {
        var (grid, ui) = _grids[hit.Grid];
        if (grid.IsDisposed) return;
        _shown = hit;
        _start = hit;
        var x = ui[hit.Column];
        // The grid takes selections in storage indexes for these selection types, display indexes otherwise (as GridSelection reads them).
        var selectionColumn = grid.SelectionType is GridSelectionType.SingleCell or GridSelectionType.SingleColumn ? grid.GetStorageColumnIndexByUIIndex(x) : x;
        grid.SelectedCells = new BlockOfCellsCollection(new[] { new BlockOfCells(hit.Row, selectionColumn) });
        grid.EnsureCellIsVisible(hit.Row, x);
        // With several result sets the grids share a scrolling panel: bring the grid itself into view too.
        for (var parent = grid.Parent; parent is not null; parent = parent.Parent)
        {
            if (parent is ScrollableControl { AutoScroll: true } panel)
            {
                panel.ScrollControlIntoView(grid);
                break;
            }
        }
    }

    // The next run disposes the grids: the hits would point at cells that are gone.
    private void OnGridGone(object sender, EventArgs e) => Close();
}
