using System;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using EnvDTE;
using Microsoft.SqlServer.Management.UI.VSIntegration;
using Microsoft.SqlServer.Management.UI.VSIntegration.Editors;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Didyma.Core.History;

namespace Didyma.Ssms.History;

[Guid("1994d80f-6ace-469f-96fa-dbf7c90b32e0")]
public sealed class QueryHistoryWindow : ToolWindowPane
{
    public QueryHistoryWindow() : base(null)
    {
        Caption = "Query History";
        Content = new QueryHistoryControl();
    }
}

/// <summary>
/// Search box over every query run, a list of matches (newest first) and the selected query in
/// full. Double-click or "Open" puts it in a new query window; "Insert" writes it at the caret of
/// the query window last used.
/// </summary>
internal sealed class QueryHistoryControl : UserControl
{
    private const int MaxShown = 500;

    private readonly TextBox _search = new() { Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(4, 3, 4, 3) };
    private readonly TextBlock _count = new() { VerticalAlignment = VerticalAlignment.Center, Opacity = 0.7 };
    private readonly ListBox _list = new() { BorderThickness = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox _preview = new()
    {
        IsReadOnly = true,
        AcceptsReturn = true,
        TextWrapping = TextWrapping.NoWrap,
        BorderThickness = new Thickness(0),
        FontFamily = new FontFamily("Consolas, Cascadia Mono, Courier New"),
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        Padding = new Thickness(8),
    };
    private readonly DispatcherTimer _searchDelay = new() { Interval = TimeSpan.FromMilliseconds(200) };

    public QueryHistoryControl()
    {
        FontFamily = Brand.Font;
        SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        foreach (var themed in new Control[] { _search, _list, _preview })
        {
            themed.SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
            themed.SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        }

        var top = new DockPanel { Margin = new Thickness(8, 8, 8, 6) };
        var icon = Brand.Mark(18);
        icon.Margin = new Thickness(0, 0, 8, 0);
        DockPanel.SetDock(icon, Dock.Left);
        DockPanel.SetDock(_count, Dock.Right);
        top.Children.Add(icon);
        top.Children.Add(_count);
        top.Children.Add(_search);
        _search.ToolTip = "Search: every word must appear in the query, server or database";

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(8, 6, 8, 8) };
        buttons.Children.Add(Button("Open in new query window", OpenSelected));
        buttons.Children.Add(Button("Insert at caret", InsertSelected));
        buttons.Children.Add(Button("Copy", () => { if (Selected is { } e) Clipboard.SetText(e.Text); }));

        var split = new Grid();
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(5, GridUnitType.Star), MinWidth = 200 });
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6, GridUnitType.Star), MinWidth = 200 });
        var splitter = new GridSplitter { Width = 4, HorizontalAlignment = HorizontalAlignment.Center, ResizeBehavior = GridResizeBehavior.PreviousAndNext };
        splitter.SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBorderBrushKey);
        Grid.SetColumn(splitter, 1);
        Grid.SetColumn(_preview, 2);
        split.Children.Add(_list);
        split.Children.Add(splitter);
        split.Children.Add(_preview);

        var root = new DockPanel();
        var stripe = new Border { Height = 2, Background = Brand.Stripe };
        DockPanel.SetDock(stripe, Dock.Top);
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(stripe);
        root.Children.Add(top);
        root.Children.Add(buttons);
        root.Children.Add(split);
        Content = root;

        _search.TextChanged += (_, _) => { _searchDelay.Stop(); _searchDelay.Start(); };
        _searchDelay.Tick += (_, _) => { _searchDelay.Stop(); Refresh(); };
        _list.SelectionChanged += (_, _) => _preview.Text = Selected?.Text ?? "";
        _list.MouseDoubleClick += (_, _) =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            OpenSelected();
        };
        _list.KeyDown += (_, e) =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (e.Key == Key.Enter) OpenSelected();
        };
        IsVisibleChanged += (_, _) => { if (IsVisible) Refresh(); };
        HistoryRecorder.History.Changed += (_, _) => _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (IsVisible) Refresh();
        });
    }

    private HistoryEntry? Selected => (_list.SelectedItem as ListBoxItem)?.Tag as HistoryEntry;

    private void Refresh()
    {
        try
        {
            var found = HistoryRecorder.History.Search(_search.Text, MaxShown);
            _list.Items.Clear();
            foreach (var entry in found)
            {
                _list.Items.Add(new ListBoxItem { Content = Row(entry), Tag = entry, Padding = new Thickness(6, 3, 6, 3) });
            }

            _count.Text = found.Count >= MaxShown ? $"{MaxShown}+ queries" : $"{found.Count} queries";
            if (_list.Items.Count > 0) _list.SelectedIndex = 0;
        }
        catch (Exception ex)
        {
            Log.Error("The query history could not be shown.", ex);
        }
    }

    private static UIElement Row(HistoryEntry entry)
    {
        var firstLine = entry.Text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
        var header = new TextBlock { Opacity = 0.75, FontSize = 11 };
        header.Inlines.Add(new Run(entry.StartedUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss", CultureInfo.CurrentCulture)) { Foreground = Brand.AccentBrush });
        header.Inlines.Add(new Run($"   {entry.Server}  ·  {entry.Database}"));
        var query = new TextBlock { Text = firstLine, FontFamily = new FontFamily("Consolas, Cascadia Mono, Courier New"), TextTrimming = TextTrimming.CharacterEllipsis };
        var panel = new StackPanel();
        panel.Children.Add(header);
        panel.Children.Add(query);
        return panel;
    }

    private static Button Button(string text, Action action)
    {
        var button = new Button { Content = text, Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(10, 3, 10, 3) };
        button.Click += (_, _) =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            action();
        };
        return button;
    }

    private void OpenSelected()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (Selected is not { } entry) return;
        try
        {
            ServiceCache.ScriptFactory.CreateNewBlankScript(ScriptType.Sql);
            if (Package.GetGlobalService(typeof(DTE)) is DTE dte && dte.ActiveDocument?.Selection is EnvDTE.TextSelection selection)
            {
                selection.Insert(entry.Text, (int)vsInsertFlags.vsInsertFlagsInsertAtStart);
            }
        }
        catch (Exception ex)
        {
            Log.Error("The query could not be opened in a new window.", ex);
        }
    }

    private void InsertSelected()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (Selected is not { } entry) return;
        try
        {
            if (Package.GetGlobalService(typeof(DTE)) is DTE dte && dte.ActiveDocument?.Selection is EnvDTE.TextSelection selection)
            {
                selection.Insert(entry.Text, (int)vsInsertFlags.vsInsertFlagsContainNewText);
                dte.ActiveDocument.Activate();
            }
        }
        catch (Exception ex)
        {
            Log.Error("The query could not be inserted.", ex);
        }
    }
}
