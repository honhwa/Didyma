using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Didyma.Core.Insights;
using Didyma.Ssms.Execution;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using TaskScheduler = System.Threading.Tasks.TaskScheduler;

namespace Didyma.Ssms.Insights;

/// <summary>Didyma › Query Insights: what the active query window's last run cost, and why.</summary>
[Guid("8a3c6f2e-5d41-4b7a-9e0c-2f6b1d8e4a73")]
public sealed class InsightsWindow : ToolWindowPane
{
    public InsightsWindow() : base(null)
    {
        Caption = "Query Insights";
        Content = new InsightsControl();
    }
}

/// <summary>A plan or STATISTICS output analysed on request (Analyze Plan, the clipboard, a file), shown until the window runs again.</summary>
internal sealed record InsightsRequest(string Source, PlanAnalysis? Plan, StatisticsReport? Statistics, string? Error = null);

/// <summary>
/// Follows the active query window and shows its last run: the cost (time, CPU, reads, waits),
/// the SET STATISTICS IO / TIME table from its Messages, and the findings of its actual plan
/// (or of a plan analysed on request) with their fixes. Reads the window only while shown.
/// </summary>
internal sealed class InsightsControl : UserControl
{
    private static readonly ConditionalWeakTable<object, InsightsRequest> s_requests = new();

    /// <summary>For when no query window is open: a request still has somewhere to go.</summary>
    private static readonly object NoWindow = new();

    private static event Action? RequestsChanged;

    private readonly StackPanel _body = new() { Margin = new Thickness(12, 4, 12, 12) };
    private readonly TextBlock _window = new() { VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
    private object? _editor;
    private int _version;

    public InsightsControl()
    {
        FontFamily = Brand.Font;
        FontSize = 12.5;
        Brand.Apply(this);
        SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);

        var root = new DockPanel();
        var toolbar = Toolbar();
        DockPanel.SetDock(toolbar, Dock.Top);
        root.Children.Add(toolbar);
        root.Children.Add(new ScrollViewer { Content = _body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        Content = root;

        Pocket.EditorTracker.FocusChanged += Follow;
        RequestsChanged += Follow;
        RunWatcher.Completed += (editor, _, _) =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            // A new run replaces what was read of the last one and what was analysed on request in its window.
            s_requests.Remove(editor);
            s_lastRuns.Remove(editor);
            if (IsVisible && ReferenceEquals(editor, _editor)) Refresh();
        };
        RunWatcher.Measured += (editor, _) =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (IsVisible && ReferenceEquals(editor, _editor)) Refresh();
        };
        IsVisibleChanged += (_, _) =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (IsVisible) Follow();
        };
    }

    /// <summary>Shows <paramref name="request"/> for the query window <paramref name="editor"/> (null: none is open).</summary>
    public static void Show(object? editor, InsightsRequest request)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        editor ??= NoWindow;
        s_requests.Remove(editor);
        s_requests.Add(editor, request);
        RequestsChanged?.Invoke();
    }

    private UIElement Toolbar()
    {
        var bar = new DockPanel { Margin = new Thickness(8, 5, 8, 5), LastChildFill = true };
        foreach (var (icon, text, tip, action) in new (ImageMoniker, string, string, Action)[]
                 {
                     (KnownMonikers.OpenFile, "Open Plan...", "Analyze a .sqlplan file", OpenPlanFile),
                     (KnownMonikers.Paste, "From Clipboard", "Analyze plan XML or SET STATISTICS IO / TIME output on the clipboard", FromClipboard),
                     (KnownMonikers.Plan, "Analyze Plan", "The estimated plan of the selection, or of the statement at the caret; nothing runs", () => AnalyzePlanCommand.Run()),
                 })
        {
            var content = new StackPanel { Orientation = Orientation.Horizontal };
            content.Children.Add(new CrispImage { Moniker = icon, Width = 16, Height = 16, Margin = new Thickness(0, 0, 5, 0) });
            content.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
            var button = new Button { Content = content, Padding = new Thickness(6, 3, 6, 3), Margin = new Thickness(6, 0, 0, 0), BorderThickness = new Thickness(0), Background = Brushes.Transparent, Cursor = Cursors.Hand, ToolTip = tip };
            button.SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
            button.Click += (_, _) =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                action();
            };
            DockPanel.SetDock(button, Dock.Right);
            bar.Children.Add(button);
        }

        bar.Children.Add(_window);
        return bar;
    }

    /// <summary>Shows the query window that had focus last.</summary>
    private void Follow()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (!IsVisible) return;
        _editor = null;
        _window.Text = "No query window";
        if (Pocket.EditorTracker.LastFocused is { } view && QueryWindows.FrameOf(view) is { } frame &&
            ErrorHandler.Succeeded(frame.GetProperty((int)__VSFPROPID.VSFPROPID_DocView, out var editor)) && editor is not null &&
            ResultsGrid.GridInternals.FindEditorType(editor.GetType()) is not null)
        {
            _editor = editor;
            // SSMS's caption: "SQLQuery3.sql - server.database (login (61))".
            _window.Text = ErrorHandler.Succeeded(frame.GetProperty((int)__VSFPROPID.VSFPROPID_Caption, out var caption)) ? caption as string ?? "" : "";
        }

        Refresh();
    }

    private void Refresh()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var editor = _editor;
        var version = ++_version;
        var cost = editor is null ? null : RunWatcher.LastCost(editor);
        s_requests.TryGetValue(editor ?? NoWindow, out var request);

        // The window's Messages and plan are read once per run, on the UI thread (WinForms controls), and parsed off it.
        LastRun? run = null;
        string? messages = null, planXml = null;
        var internals = editor is null ? null : ResultsGrid.GridInternals.FindEditorType(editor.GetType()) is { } type ? InsightsInternals.For(type) : null;
        if (editor is not null && !s_lastRuns.TryGetValue(editor, out run))
        {
            messages = internals?.Messages(editor);
            planXml = internals?.PlanXml(editor);
        }

        _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
        {
            if (editor is not null && run is null)
            {
                await TaskScheduler.Default;
                run = Parse(messages, planXml, internals is not null && messages is not null);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                s_lastRuns.Remove(editor);
                s_lastRuns.Add(editor, run);
            }

            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (version != _version) return;
            var plan = request?.Plan ?? (request?.Error is null ? run?.Plan : null);
            var source = request?.Plan is not null ? request.Source : plan is null ? null : plan.IsActual ? "Actual plan of the last run" : "Estimated plan shown in the window";
            Render(editor, cost, request?.Statistics ?? run?.Statistics, plan, source, request?.Error ?? run?.Error, run?.MessagesRead ?? true);
        });
    }

    /// <summary>What the window's last run left in its Messages and plan tabs.</summary>
    private sealed record LastRun(StatisticsReport? Statistics, PlanAnalysis? Plan, string? Error, bool MessagesRead);

    private static readonly ConditionalWeakTable<object, LastRun> s_lastRuns = new();

    private static LastRun Parse(string? messages, string? planXml, bool messagesRead)
    {
        try
        {
            return new LastRun(messages is null ? null : StatisticsReport.Parse(messages), planXml is null ? null : PlanAnalyzer.Analyze(planXml), null, messagesRead);
        }
        catch (FormatException ex)
        {
            return new LastRun(messages is null ? null : StatisticsReport.Parse(messages), null, ex.Message, messagesRead);
        }
        catch (Exception ex)
        {
            Log.Error("Query Insights could not read the last run.", ex);
            return new LastRun(null, null, null, messagesRead);
        }
    }

    private void Render(object? editor, RunCost? cost, StatisticsReport? statistics, PlanAnalysis? plan, string? planSource, string? error, bool messagesRead)
    {
        _body.Children.Clear();

        Section("Last run");
        if (editor is null)
        {
            Hint("Open a query window and run a query to see what it cost.");
        }
        else if (cost is null)
        {
            Hint(Options.UserSettings.Current.InsightsRunCost
                ? "Run a query in this window to see its time, CPU, reads and waits."
                : "Run cost is off: Didyma › Settings › Insights.");
        }
        else
        {
            RunCostView(cost);
        }

        Section("Statistics IO and time");
        if (statistics is { IsEmpty: false })
        {
            StatisticsView(statistics);
        }
        else
        {
            Hint(messagesRead
                ? "Run with SET STATISTICS IO, TIME ON (or Query › Query Options › Advanced) to see the reads of every table and the time of every statement here."
                : "Copy the Messages tab, then From Clipboard.");
        }

        Section("Plan");
        if (error is not null)
        {
            Hint(error);
        }
        else if (plan is null)
        {
            Hint("Turn on Include Actual Execution Plan (Ctrl+M) before you run, or Analyze Plan for the statement at the caret (nothing runs).");
        }
        else
        {
            PlanView(plan, planSource);
        }
    }

    private void RunCostView(RunCost cost)
    {
        var culture = CultureInfo.CurrentCulture;
        var tiles = new WrapPanel { Margin = new Thickness(0, 2, 0, 0) };
        tiles.Children.Add(Tile("Elapsed", RunCost.Duration(cost.Elapsed), null));
        if (cost.HasCounters)
        {
            tiles.Children.Add(Tile("CPU", RunCost.Milliseconds(cost.CpuMs!.Value), null));
            tiles.Children.Add(Tile("Logical reads", cost.LogicalReads!.Value.ToString("N0", culture), RunCost.Megabytes(cost.LogicalReadsMb!.Value)));
            tiles.Children.Add(Tile("Physical reads", cost.PhysicalReads!.Value.ToString("N0", culture), null));
            tiles.Children.Add(Tile("Writes", cost.Writes!.Value.ToString("N0", culture), null));
        }

        if (cost.Rows is { } rows) tiles.Children.Add(Tile("Rows", rows.ToString("N0", culture), null));
        _body.Children.Add(tiles);

        if (!cost.HasCounters)
        {
            Hint((cost.Note is null ? "" : char.ToUpperInvariant(cost.Note[0]) + cost.Note.Substring(1) + ". ") +
                 "Didyma measures a run as the difference of its session before and after it: with VIEW SERVER STATE from a connection of its own, without it from the window's own connection between runs.");
        }
        else if (cost.Waits.Count > 0)
        {
            var total = cost.Waits.Sum(w => w.Value);
            Table(new[] { "Wait", "Time", "Share" }, new[] { false, true, true },
                cost.Waits.Take(5).Select(w => new[] { w.Key, RunCost.Milliseconds(w.Value), (w.Value / (double)total).ToString("P0", culture) }), null);
        }
        else
        {
            Hint("The run did not wait on anything worth a millisecond.");
        }
    }

    private void StatisticsView(StatisticsReport report)
    {
        var culture = CultureInfo.CurrentCulture;
        string N(long value) => value.ToString("N0", culture);
        string[] Row(TableIo t) => new[] { t.Table, N(t.ScanCount), N(t.LogicalReads), N(t.PhysicalReads), N(t.ReadAheadReads), N(t.LobLogicalReads), N(t.LobPhysicalReads), report.Share(t).ToString("P0", culture) };
        if (report.Tables.Count > 0)
        {
            Table(new[] { "Table", "Scans", "Logical", "Physical", "Read-ahead", "LOB logical", "LOB physical", "% of reads" },
                new[] { false, true, true, true, true, true, true, true }, report.Tables.Select(Row), Row(report.Total));
        }

        if (report.Statements.Count > 0)
        {
            Table(new[] { "Statement", "CPU", "Elapsed", "Logical reads" }, new[] { false, true, true, true },
                report.Statements.Select(s => new[] { s.Number.ToString(culture), RunCost.Milliseconds(s.CpuMs), RunCost.Milliseconds(s.ElapsedMs), N(s.LogicalReads) }),
                report.CompileCpuMs + report.CompileElapsedMs > 0 ? new[] { "Compile", RunCost.Milliseconds(report.CompileCpuMs), RunCost.Milliseconds(report.CompileElapsedMs), "" } : null);
        }
    }

    private void PlanView(PlanAnalysis plan, string? source)
    {
        var statements = plan.Statements.Count == 1 ? "1 statement" : $"{plan.Statements.Count} statements";
        Hint($"{source ?? (plan.IsActual ? "Actual plan" : "Estimated plan")} · {statements}");
        if (plan.Findings.Count == 0)
        {
            Hint("Nothing to fix in this plan.");
            return;
        }

        foreach (var finding in plan.Findings) _body.Children.Add(Card(finding, plan.Statements.Count > 1));
    }

    private static UIElement Card(PlanFinding finding, bool numbered)
    {
        var text = new StackPanel();
        text.Children.Add(new TextBlock { Text = finding.Title, FontWeight = FontWeights.SemiBold, FontSize = 13, TextWrapping = TextWrapping.Wrap });
        var where = string.Join(" · ", new[]
        {
            numbered ? $"Query {finding.Statement}" : null,
            finding.Operator is null ? null : $"{finding.Operator} (node {finding.NodeId})",
            Shorten(finding.StatementText, 90),
        }.Where(s => !string.IsNullOrEmpty(s)));
        text.Children.Add(new TextBlock { Text = where, Opacity = 0.7, FontSize = 11.5, Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = finding.StatementText });
        text.Children.Add(new TextBlock { Text = finding.Advice, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });
        if (finding.Fix is { } fix)
        {
            var copy = new Button { Content = "Copy", Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Top, Cursor = Cursors.Hand, ToolTip = "Copy the statement", Background = Brand.AccentBrush, Foreground = Brushes.White, BorderThickness = new Thickness(0) };
            copy.Click += (_, _) => Clipboard.SetText(fix);
            var code = new TextBox
            {
                Text = fix, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new Thickness(0), Background = Brushes.Transparent,
                FontFamily = new FontFamily("Consolas"), FontSize = 12,
            };
            code.SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
            var line = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
            DockPanel.SetDock(copy, Dock.Right);
            line.Children.Add(copy);
            line.Children.Add(new Border { Child = code, Padding = new Thickness(6, 4, 6, 4), CornerRadius = new CornerRadius(4), Background = Shade(0.08) });
            text.Children.Add(line);
        }

        var card = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        var bar = new Border { Width = 3, CornerRadius = new CornerRadius(2), Background = Brand.AccentBrush, Margin = new Thickness(0, 1, 10, 1) };
        DockPanel.SetDock(bar, Dock.Left);
        card.Children.Add(bar);
        card.Children.Add(text);
        return card;
    }

    private void Section(string title)
    {
        var header = new StackPanel { Margin = new Thickness(0, 14, 0, 4) };
        header.Children.Add(new TextBlock { Text = title.ToUpperInvariant(), FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = Brand.AccentBrush });
        header.Children.Add(new Border { Height = 2, Width = 40, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0), Background = Brand.Stripe, CornerRadius = new CornerRadius(1) });
        _body.Children.Add(header);
    }

    private void Hint(string text) =>
        _body.Children.Add(new TextBlock { Text = text, Opacity = 0.75, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 2) });

    private static UIElement Tile(string label, string value, string? sub)
    {
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = label, FontSize = 11, Opacity = 0.7 });
        var line = new StackPanel { Orientation = Orientation.Horizontal };
        line.Children.Add(new TextBlock { Text = value, FontFamily = Brand.Display, FontSize = 18, FontWeight = FontWeights.SemiBold });
        if (sub is not null) line.Children.Add(new TextBlock { Text = sub, Opacity = 0.7, Margin = new Thickness(6, 0, 0, 3), VerticalAlignment = VerticalAlignment.Bottom });
        panel.Children.Add(line);
        return new Border { Child = panel, Padding = new Thickness(10, 6, 12, 6), Margin = new Thickness(0, 4, 8, 0), CornerRadius = new CornerRadius(6), Background = Shade(0.06), MinWidth = 90 };
    }

    /// <summary>A table of text cells; <paramref name="right"/> aligns a column's cells right; the footer row is bold under a line.</summary>
    private void Table(string[] headers, bool[] right, IEnumerable<string[]> rows, string[]? footer)
    {
        var grid = new Grid { Margin = new Thickness(0, 6, 0, 2), HorizontalAlignment = HorizontalAlignment.Left };
        for (var c = 0; c < headers.Length; c++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var r = 0;
        void Add(string[] cells, FontWeight weight, double opacity)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (var c = 0; c < cells.Length; c++)
            {
                var cell = new TextBlock
                {
                    Text = cells[c], FontWeight = weight, Opacity = opacity, Margin = new Thickness(c == 0 ? 0 : 18, 2, 0, 2),
                    TextAlignment = right[c] ? TextAlignment.Right : TextAlignment.Left, HorizontalAlignment = right[c] ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                };
                Grid.SetRow(cell, r);
                Grid.SetColumn(cell, c);
                grid.Children.Add(cell);
            }

            r++;
        }

        Add(headers, FontWeights.SemiBold, 0.7);
        foreach (var row in rows) Add(row, FontWeights.Normal, 1);
        if (footer is not null)
        {
            var line = new Border { Height = 1, Background = Shade(0.25), Margin = new Thickness(0, 2, 0, 0) };
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(line, r++);
            Grid.SetColumnSpan(line, headers.Length);
            grid.Children.Add(line);
            Add(footer, FontWeights.SemiBold, 1);
        }

        _body.Children.Add(grid);
    }

    /// <summary>The theme's text colour, faint: a background that works on light and dark themes alike.</summary>
    private static Brush Shade(double opacity)
    {
        var brush = new SolidColorBrush(((SolidColorBrush?)Application.Current?.TryFindResource(EnvironmentColors.ToolWindowTextBrushKey))?.Color ?? Colors.Gray) { Opacity = opacity };
        brush.Freeze();
        return brush;
    }

    private static string Shorten(string text, int max) => text.Length <= max ? text : text.Substring(0, max - 1) + "\u2026";

    private void OpenPlanFile()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "Execution plans (*.sqlplan)|*.sqlplan|XML files (*.xml)|*.xml|All files (*.*)|*.*" };
        if (dialog.ShowDialog() != true) return;
        try
        {
            Show(_editor, AnalyzeText(File.ReadAllText(dialog.FileName), Path.GetFileName(dialog.FileName)));
        }
        catch (Exception ex)
        {
            Show(_editor, new InsightsRequest(Path.GetFileName(dialog.FileName), null, null, $"The plan could not be read: {ex.Message}"));
        }
    }

    private void FromClipboard()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var text = Clipboard.ContainsText() ? Clipboard.GetText() : "";
        // A copied path to a saved plan works too.
        var path = text.Trim().Trim('"');
        if (path.EndsWith(".sqlplan", StringComparison.OrdinalIgnoreCase) && File.Exists(path)) text = File.ReadAllText(path);
        Show(_editor, AnalyzeText(text, "From the clipboard"));
    }

    /// <summary>Plan XML, or else SET STATISTICS IO / TIME output.</summary>
    private static InsightsRequest AnalyzeText(string text, string source)
    {
        if (text.IndexOf("ShowPlanXML", StringComparison.Ordinal) >= 0)
        {
            try
            {
                return new InsightsRequest(source, PlanAnalyzer.Analyze(text), null);
            }
            catch (FormatException ex)
            {
                return new InsightsRequest(source, null, null, ex.Message);
            }
        }

        var statistics = StatisticsReport.Parse(text);
        return statistics.IsEmpty
            ? new InsightsRequest(source, null, null, "There is neither showplan XML nor SET STATISTICS IO / TIME output in it.")
            : new InsightsRequest(source, null, statistics);
    }
}
