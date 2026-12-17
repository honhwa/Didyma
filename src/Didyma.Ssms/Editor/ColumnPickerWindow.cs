using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Didyma.Core.Catalog;
using Didyma.Core.Completion;
using Didyma.Core.Expansion;
using Didyma.Core.Matching;
using Didyma.Ssms.Catalog;
using Didyma.Ssms.Options;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;

namespace Didyma.Ssms.Editor;

/// <summary>
/// Pick Columns: a search box over the columns of the query at the caret, grouped by table, each
/// with a checkbox. Space picks, Ctrl+A picks every column shown, Enter writes the picks at the
/// caret in the order they were picked, Esc closes. It opens with what the catalog has loaded and
/// fills in the rest when it arrives, so it never waits for the server.
/// </summary>
internal sealed class ColumnPickerWindow : Window
{
    private sealed record Row(ResolvedTable Table, ColumnInfo Column)
    {
        public string Key => Table.Qualifier + "." + Column.Name;
    }

    private static ColumnPickerWindow? s_open;

    private readonly IWpfTextView _view;
    private readonly ICatalogSource _catalog;
    private readonly string? _database;
    private readonly string _text;
    private readonly int _position;
    private readonly CancellationTokenSource _closed = new();
    private readonly List<string> _picked = new(); // row keys, in pick order: they outlive a refresh
    private readonly Dictionary<string, (CheckBox Check, TextBlock Order)> _marks = new();
    private readonly TextBox _search = new() { BorderThickness = new Thickness(0), Padding = new Thickness(6, 4, 6, 4), FontSize = 14, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly ListBox _list = new() { BorderThickness = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly TextBlock _empty = new() { Margin = new Thickness(14, 12, 14, 12), Opacity = 0.7, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _status = new() { Margin = new Thickness(10, 4, 10, 6), FontSize = 11.5, Foreground = Brand.AccentBrush, FontWeight = FontWeights.SemiBold };
    private ColumnPicker _picker;

    /// <summary>Opens the picker at the caret of <paramref name="view"/>, replacing one already open.</summary>
    public static void Open(IWpfTextView view)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        s_open?.Close();
        try
        {
            var window = new ColumnPickerWindow(view);
            window.Closed += (_, _) => { if (s_open == window) s_open = null; };
            s_open = window;
            window.Show();
            window.Activate();
            window._search.Focus();
        }
        catch (Exception ex)
        {
            Log.Error("Pick Columns could not open.", ex);
            s_open = null;
        }
    }

    private ColumnPickerWindow(IWpfTextView view)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _view = view;
        var connection = ActiveConnection.Capture();
        _catalog = connection is null ? EmptyCatalog.Instance : CatalogStore.For(connection);
        _database = connection?.Database;
        _text = view.TextBuffer.CurrentSnapshot.GetText();
        _position = Target().Start.Position;
        _picker = Read();

        FontFamily = Brand.Font;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        Width = 400;
        Height = 440;
        Title = "Didyma Pick Columns";
        new WindowInteropHelper(this).Owner = System.Diagnostics.Process.GetCurrentProcess().MainWindowHandle;
        ThemedDialogStyleLoader.SetUseDefaultThemedDialogStyles(this, true); // themed checkboxes
        Content = Build();
        PlaceAtCaret();

        _search.TextChanged += (_, _) => Refresh();
        _list.PreviewMouseLeftButtonUp += (_, _) => _search.Focus(); // a click selects; typing still searches
        PreviewKeyDown += OnKey;
        Deactivated += (_, _) => { if (IsVisible) Close(); };
        Closed += (_, _) => _closed.Cancel();
        Refresh();
        if (_picker.Loading && _catalog is ServerCatalog server) _ = FillInWhenLoadedAsync(server);
    }

    private Row? Selected => (_list.SelectedItem as ListBoxItem)?.Tag as Row;

    private IEnumerable<Row> AllRows => _picker.Tables.SelectMany(t => t.Object.Columns.Select(c => new Row(t, c)));

    private ColumnPicker Read() => ColumnPicker.At(_text, _position, _catalog, _database, UserSettings.Current.QualifyColumns);

    /// <summary>Where the columns go: over the selection, or at the caret.</summary>
    private SnapshotSpan Target() => _view.Selection.IsEmpty
        ? new SnapshotSpan(_view.Caret.Position.BufferPosition, 0)
        : _view.Selection.StreamSelectionSpan.SnapshotSpan;

    private UIElement Build()
    {
        foreach (var themed in new Control[] { _search, _list })
        {
            themed.SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
            themed.SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        }

        var top = new DockPanel { Margin = new Thickness(8, 8, 8, 6) };
        var mark = Brand.Mark(18);
        mark.Margin = new Thickness(2, 0, 10, 0);
        DockPanel.SetDock(mark, Dock.Left);
        top.Children.Add(mark);
        AutomationProperties.SetName(_search, "Search columns");
        var searchBorder = new Border { Child = _search, CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1) };
        searchBorder.SetResourceReference(Border.BorderBrushProperty, EnvironmentColors.ToolWindowBorderBrushKey);
        top.Children.Add(searchBorder);

        var body = new Grid();
        body.Children.Add(_list);
        body.Children.Add(_empty);

        var hints = new TextBlock { Margin = new Thickness(10, 4, 10, 6), Opacity = 0.65, FontSize = 11.5 };
        hints.Inlines.Add(Shortcut("Space")); hints.Inlines.Add(" pick   ");
        hints.Inlines.Add(Shortcut("Ctrl+A")); hints.Inlines.Add(" all shown   ");
        hints.Inlines.Add(Shortcut("Enter")); hints.Inlines.Add(" insert   ");
        hints.Inlines.Add(Shortcut("Esc")); hints.Inlines.Add(" close");
        var bottom = new DockPanel();
        DockPanel.SetDock(_status, Dock.Right);
        bottom.Children.Add(_status);
        bottom.Children.Add(hints);
        var bottomBorder = new Border { Child = bottom, BorderThickness = new Thickness(0, 1, 0, 0) };
        bottomBorder.SetResourceReference(Border.BorderBrushProperty, EnvironmentColors.ToolWindowBorderBrushKey);

        var layout = new DockPanel();
        var stripe = new Border { Height = 2, Background = Brand.Stripe, CornerRadius = new CornerRadius(8, 8, 0, 0) };
        DockPanel.SetDock(stripe, Dock.Top);
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(bottomBorder, Dock.Bottom);
        layout.Children.Add(stripe);
        layout.Children.Add(top);
        layout.Children.Add(bottomBorder);
        layout.Children.Add(body);

        var chrome = new Border
        {
            Child = layout,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 14, 14),
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 16, ShadowDepth = 3, Opacity = 0.4 },
        };
        chrome.SetResourceReference(Border.BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        chrome.SetResourceReference(Border.BorderBrushProperty, EnvironmentColors.ToolWindowBorderBrushKey);
        chrome.SetResourceReference(TextElement.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        return chrome;
    }

    private static Run Shortcut(string text) => new(text) { FontWeight = FontWeights.SemiBold, Foreground = Brand.AccentBrush };

    /// <summary>Lists the columns that match the search under their table, keeping the selected one selected.</summary>
    private void Refresh()
    {
        var typed = _search.Text.Trim();
        var selected = Selected?.Key;
        _list.Items.Clear();
        _marks.Clear();
        foreach (var table in _picker.Tables)
        {
            var rows = table.Object.Columns.Where(c => NameMatcher.Score(typed, c.Name) > 0).Select(c => new Row(table, c)).ToList();
            if (rows.Count == 0) continue;
            _list.Items.Add(Header(table));
            foreach (var row in rows) _list.Items.Add(Item(row));
        }

        var items = _list.Items.Cast<ListBoxItem>().ToList();
        _list.SelectedItem = items.FirstOrDefault(i => (i.Tag as Row)?.Key == selected) ?? items.FirstOrDefault(i => i.Tag is Row);
        _empty.Text = _list.Items.Count > 0 ? "" :
            _picker.Tables.Count > 0 ? "No column matches." :
            _picker.Loading ? "Loading…" :
            "No tables in the query at the caret.";
        _empty.Visibility = _empty.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateMarks();
    }

    private static ListBoxItem Header(ResolvedTable table)
    {
        var name = (table.Object.Schema.Length > 0 ? table.Object.Schema + "." : "") + table.Object.Name;
        var text = new TextBlock { Margin = new Thickness(0, 4, 0, 1) };
        text.Inlines.Add(new Run(table.Qualifier) { FontWeight = FontWeights.SemiBold, Foreground = Brand.AccentBrush });
        if (!string.Equals(name, table.Qualifier, StringComparison.OrdinalIgnoreCase)) text.Inlines.Add(new Run("   " + name) { FontSize = 11.5 });
        // A heading, not a choice: arrows skip it and clicks pass through.
        return new ListBoxItem { Content = text, Focusable = false, IsHitTestVisible = false, Opacity = 0.9 };
    }

    private ListBoxItem Item(Row row)
    {
        var check = new CheckBox { Focusable = false, VerticalAlignment = VerticalAlignment.Center };
        check.Click += (_, _) => Toggle(row);
        AutomationProperties.SetName(check, row.Column.Name);
        var order = new TextBlock { Width = 18, Foreground = Brand.AccentBrush, FontWeight = FontWeights.SemiBold, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        var type = new TextBlock { Text = row.Column.Type, Opacity = 0.6, FontSize = 11.5, Margin = new Thickness(12, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center };
        var name = new TextBlock { Text = row.Column.Name, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(check, Dock.Left);
        DockPanel.SetDock(order, Dock.Left);
        DockPanel.SetDock(type, Dock.Right);
        var line = new DockPanel { Margin = new Thickness(10, 1, 0, 1) };
        line.Children.Add(check);
        line.Children.Add(order);
        line.Children.Add(type);
        line.Children.Add(name);
        _marks[row.Key] = (check, order);
        return new ListBoxItem { Content = line, Tag = row };
    }

    /// <summary>Ticks the picked rows and numbers them in pick order, which is the order Enter writes.</summary>
    private void UpdateMarks()
    {
        foreach (var mark in _marks)
        {
            var index = _picked.IndexOf(mark.Key);
            mark.Value.Check.IsChecked = index >= 0;
            mark.Value.Order.Text = index >= 0 ? (index + 1).ToString(CultureInfo.CurrentCulture) : "";
        }

        _status.Text = _picker.Loading ? "Loading…" : _picked.Count > 0 ? $"{_picked.Count} picked" : "";
    }

    private void Toggle(Row row)
    {
        if (!_picked.Remove(row.Key)) _picked.Add(row.Key);
        UpdateMarks();
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        switch (e.Key)
        {
            case Key.Escape:
                Close();
                break;
            case Key.Enter:
                Insert();
                break;
            case Key.Down:
            case Key.Up:
                Move(e.Key == Key.Down ? 1 : -1);
                break;
            case Key.Space:
                if (Selected is { } row) Toggle(row);
                break;
            case Key.A when (Keyboard.Modifiers & ModifierKeys.Control) != 0:
                foreach (var shown in _list.Items.Cast<ListBoxItem>().Select(i => i.Tag).OfType<Row>().Where(r => !_picked.Contains(r.Key))) _picked.Add(shown.Key);
                UpdateMarks();
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    /// <summary>To the next column up or down, over the table headings.</summary>
    private void Move(int step)
    {
        for (var i = _list.SelectedIndex + step; i >= 0 && i < _list.Items.Count; i += step)
        {
            if ((_list.Items[i] as ListBoxItem)?.Tag is not Row) continue;
            _list.SelectedIndex = i;
            _list.ScrollIntoView(_list.SelectedItem);
            return;
        }
    }

    /// <summary>Writes the picks in pick order (or the selected column when none is picked) and closes.</summary>
    private void Insert()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var rows = AllRows.ToList();
        var picks = _picked.Select(key => rows.FirstOrDefault(r => r.Key == key)).OfType<Row>().ToList();
        if (picks.Count == 0 && Selected is { } selected) picks.Add(selected);
        if (picks.Count == 0) return;

        var text = _picker.Write(picks.Select(r => (r.Table, r.Column)));
        Close();
        try
        {
            var span = Target();
            var after = _view.TextBuffer.Replace(span, text);
            _view.Selection.Clear();
            _view.Caret.MoveTo(new SnapshotPoint(after, span.Start.Position + text.Length));
            ((UIElement)_view).Focus();
        }
        catch (Exception ex)
        {
            Log.Error("Pick Columns could not insert the columns.", ex);
        }
    }

    /// <summary>Re-reads the query once the tables still loading are in, keeping the search and the picks.</summary>
    private async Task FillInWhenLoadedAsync(ServerCatalog server)
    {
        try
        {
            for (var tries = 0; tries < 3 && _picker.Loading; tries++)
            {
                await server.WaitForPendingAsync(TimeSpan.FromSeconds(20), _closed.Token);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(_closed.Token);
                _picker = Read();
                Refresh();
            }
        }
        catch (OperationCanceledException)
        {
            // Closed before the catalog came in.
        }
        catch (Exception ex)
        {
            Log.Error("Pick Columns could not refresh after loading.", ex);
        }
    }

    private void PlaceAtCaret()
    {
        try
        {
            var zoom = _view.ZoomLevel / 100;
            var line = _view.TextViewLines.GetTextViewLineContainingBufferPosition(_view.Caret.Position.BufferPosition);
            var local = new Point((_view.Caret.Left - _view.ViewportLeft) * zoom, ((line?.Bottom ?? _view.Caret.Bottom) - _view.ViewportTop) * zoom + 4);
            var device = _view.VisualElement.PointToScreen(local);
            var dip = PresentationSource.FromVisual(_view.VisualElement)?.CompositionTarget?.TransformFromDevice.Transform(device) ?? device;
            var area = SystemParameters.WorkArea;
            Left = Math.Max(area.Left, Math.Min(dip.X, area.Right - Width));
            Top = dip.Y + Height > area.Bottom ? Math.Max(area.Top, dip.Y - Height - 24) : dip.Y;
        }
        catch
        {
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
    }
}
