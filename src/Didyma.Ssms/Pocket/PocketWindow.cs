using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Didyma.Core.Expansion;
using Didyma.Core.Snippets;
using Didyma.Ssms.History;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;

namespace Didyma.Ssms.Pocket;

/// <summary>
/// The Pocket (Ctrl+Shift+V): a search-first window at the caret over three shelves —
/// <list type="bullet">
/// <item>Clipboard: everything copied anywhere while SSMS runs;</item>
/// <item>Library: the snippets, by category, including queries saved here;</item>
/// <item>History: every query run.</item>
/// </list>
/// Enter puts the selected item at the caret; Ctrl+S saves the editor's selection, or the selected
/// item, into the library under a name and category, where Tab and the completion list find it too.
/// </summary>
internal sealed class PocketWindow : Window
{
    public enum Shelf
    {
        Clipboard,
        Library,
        History,
    }

    private sealed record Entry(string Header, string Title, string Text, Snippet? Snippet, ClipboardItem? Clip);

    private static PocketWindow? s_open;

    private readonly IWpfTextView _view;
    private readonly string _editorSelection;
    private readonly TextBox _search = new() { BorderThickness = new Thickness(0), Padding = new Thickness(6, 4, 6, 4), FontSize = 14, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly StackPanel _tabs = new() { Orientation = Orientation.Horizontal };
    private readonly ListBox _list = new() { BorderThickness = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox _preview = new()
    {
        IsReadOnly = true, BorderThickness = new Thickness(0), FontFamily = new FontFamily("Consolas, Cascadia Mono, Courier New"),
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(10, 8, 10, 8),
    };
    private readonly Grid _saveForm = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(10, 6, 10, 8) };
    private readonly TextBox _saveName = new();
    private readonly ComboBox _saveCategory = new() { IsEditable = true };
    private readonly TextBox _saveDescription = new();
    private Shelf _shelf;
    private string _saveText = "";

    /// <summary>Opens the Pocket at the caret of <paramref name="view"/>; a second press closes it.</summary>
    public static void Toggle(IWpfTextView view, Shelf shelf = Shelf.Clipboard)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (s_open is not null)
        {
            s_open.Close();
            return;
        }

        try
        {
            s_open = new PocketWindow(view, shelf);
            s_open.Closed += (_, _) => s_open = null;
            s_open.Show();
            s_open.Activate();
            s_open._search.Focus();
        }
        catch (Exception ex)
        {
            Log.Error("The Pocket could not open.", ex);
            s_open = null;
        }
    }

    private PocketWindow(IWpfTextView view, Shelf shelf)
    {
        _view = view;
        _shelf = shelf;
        FontFamily = Brand.Font;
        _editorSelection = view.Selection.IsEmpty ? "" : view.Selection.StreamSelectionSpan.GetText();

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        Width = 820;
        Height = 440;
        Title = "Didyma Pocket";
        new WindowInteropHelper(this).Owner = Process.MainWindowHandle();
        Content = Build();
        PlaceAtCaret();

        _search.TextChanged += (_, _) => Refresh();
        _list.SelectionChanged += (_, _) => _preview.Text = (Selected?.Snippet is { } s ? s.Body.Replace(Snippet.CursorMarker, "▌") : Selected?.Text) ?? "";
        _list.MouseDoubleClick += (_, _) =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Insert();
        };
        PreviewKeyDown += OnKey;
        Deactivated += (_, _) => { if (IsVisible) Close(); };
        ClipboardRing.Changed += OnClipboardChanged;
        Closed += (_, _) => ClipboardRing.Changed -= OnClipboardChanged;
        Refresh();
    }

    private Entry? Selected => (_list.SelectedItem as ListBoxItem)?.Tag as Entry;

    private UIElement Build()
    {
        foreach (var themed in new Control[] { _search, _list, _preview, _saveName, _saveDescription })
        {
            themed.SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
            themed.SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        }

        var top = new DockPanel { Margin = new Thickness(8, 8, 8, 6) };
        var mark = Brand.Mark(18);
        mark.Margin = new Thickness(2, 0, 10, 0);
        DockPanel.SetDock(mark, Dock.Left);
        DockPanel.SetDock(_tabs, Dock.Left);
        top.Children.Add(mark);
        top.Children.Add(_tabs);
        var searchBorder = new Border { Child = _search, CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1), Margin = new Thickness(12, 0, 0, 0) };
        searchBorder.SetResourceReference(Border.BorderBrushProperty, EnvironmentColors.ToolWindowBorderBrushKey);
        top.Children.Add(searchBorder);

        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(330) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var previewBorder = new Border { Child = _preview, BorderThickness = new Thickness(1, 0, 0, 0) };
        previewBorder.SetResourceReference(Border.BorderBrushProperty, EnvironmentColors.ToolWindowBorderBrushKey);
        Grid.SetColumn(previewBorder, 1);
        body.Children.Add(_list);
        body.Children.Add(previewBorder);

        BuildSaveForm();

        var hints = new TextBlock { Margin = new Thickness(10, 4, 10, 6), Opacity = 0.65, FontSize = 11.5 };
        hints.Inlines.Add(Shortcut("Enter")); hints.Inlines.Add(" insert   ");
        hints.Inlines.Add(Shortcut("Ctrl+S")); hints.Inlines.Add(_editorSelection.Length > 0 ? " save the editor selection to the library   " : " save to the library   ");
        hints.Inlines.Add(Shortcut("Tab")); hints.Inlines.Add(" next shelf   ");
        hints.Inlines.Add(Shortcut("Ctrl+Del")); hints.Inlines.Add(" forget a clipboard item   ");
        hints.Inlines.Add(Shortcut("Esc")); hints.Inlines.Add(" close");

        var bottom = new StackPanel();
        bottom.Children.Add(_saveForm);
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
        chrome.SetResourceReference(TextElement.FontFamilyProperty, VsFonts.EnvironmentFontFamilyKey);
        return chrome;
    }

    private static Run Shortcut(string text) => new(text) { FontWeight = FontWeights.SemiBold, Foreground = Brand.AccentBrush };

    private void BuildSaveForm()
    {
        _saveForm.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _saveForm.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _saveForm.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
        _saveForm.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var fields = new (string Label, FrameworkElement Field)[] { ("Name (what you type + Tab)", _saveName), ("Category", _saveCategory), ("Description", _saveDescription) };
        for (var i = 0; i < fields.Length; i++)
        {
            var cell = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
            cell.Children.Add(new TextBlock { Text = fields[i].Label, Opacity = 0.7, FontSize = 11 });
            cell.Children.Add(fields[i].Field);
            Grid.SetColumn(cell, i);
            _saveForm.Children.Add(cell);
        }

        var save = new Button { Content = "Save", Padding = new Thickness(14, 2, 14, 2), VerticalAlignment = VerticalAlignment.Bottom };
        save.Click += (_, _) => Save();
        Grid.SetColumn(save, 3);
        _saveForm.Children.Add(save);
    }

    private void Refresh()
    {
        var words = _search.Text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        bool Matches(Entry e) => words.All(w =>
            e.Title.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0 || e.Header.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0 ||
            e.Text.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0);

        var shelves = new Dictionary<Shelf, IReadOnlyList<Entry>>
        {
            [Shelf.Clipboard] = ClipboardRing.Snapshot.Select(c => new Entry($"{c.CopiedAt:HH:mm:ss}  {c.Source}", FirstLine(c.Text), c.Text, null, c)).ToList(),
            [Shelf.Library] = SnippetStore.All.Select(s => new Entry(s.Category.Length > 0 ? s.Category : "My snippets", $"{s.Name}  —  {s.Description}", s.Body, s, null)).ToList(),
            [Shelf.History] = HistoryRecorder.History.Search(null, 400)
                .Select(h => new Entry($"{h.StartedUtc.ToLocalTime().ToString("dd.MM HH:mm", CultureInfo.CurrentCulture)}  {h.Server} · {h.Database}", FirstLine(h.Text), h.Text, null, null)).ToList(),
        };

        _tabs.Children.Clear();
        foreach (var shelf in shelves.Keys)
        {
            var count = shelves[shelf].Count(Matches);
            var label = new TextBlock { Text = $"{shelf}  {count}", Margin = new Thickness(10, 3, 10, 3), FontWeight = shelf == _shelf ? FontWeights.SemiBold : FontWeights.Normal };
            var tab = new Border { Child = label, CornerRadius = new CornerRadius(4), Margin = new Thickness(0, 0, 4, 0), Cursor = Cursors.Hand, Background = shelf == _shelf ? Brand.SelectionBrush : Brushes.Transparent };
            var target = shelf;
            tab.MouseLeftButtonDown += (_, e) => { _shelf = target; Refresh(); _search.Focus(); e.Handled = true; };
            _tabs.Children.Add(tab);
        }

        _list.Items.Clear();
        foreach (var entry in shelves[_shelf].Where(Matches).Take(500))
        {
            var header = new TextBlock { Text = entry.Header, FontSize = 11, Foreground = Brand.AccentBrush };
            var title = new TextBlock { Text = entry.Title, TextTrimming = TextTrimming.CharacterEllipsis, FontFamily = entry.Snippet is null ? new FontFamily("Consolas, Cascadia Mono, Courier New") : FontFamily };
            var stack = new StackPanel { Margin = new Thickness(2, 2, 2, 3) };
            stack.Children.Add(header);
            stack.Children.Add(title);
            _list.Items.Add(new ListBoxItem { Content = stack, Tag = entry });
        }

        if (_list.Items.Count > 0) _list.SelectedIndex = 0;
        else _preview.Text = _shelf == Shelf.Clipboard && _search.Text.Length == 0 ? "Copy some text anywhere — it shows up here." : "";
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        var form = _saveForm.Visibility == Visibility.Visible;
        switch (e.Key)
        {
            case Key.Escape:
                if (form) { _saveForm.Visibility = Visibility.Collapsed; _search.Focus(); }
                else Close();
                break;
            case Key.Enter when form:
                Save();
                break;
            case Key.Enter:
                Insert();
                break;
            case Key.Down when !form:
            case Key.Up when !form:
                if (_list.Items.Count == 0) return;
                _list.SelectedIndex = Math.Max(0, Math.Min(_list.Items.Count - 1, _list.SelectedIndex + (e.Key == Key.Down ? 1 : -1)));
                _list.ScrollIntoView(_list.SelectedItem);
                break;
            case Key.Tab when !form:
                _shelf = (Shelf)(((int)_shelf + ((Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? 2 : 1)) % 3);
                Refresh();
                break;
            case Key.S when ctrl:
                OpenSaveForm();
                break;
            case Key.Delete when ctrl && Selected?.Clip is { } clip:
                ClipboardRing.Remove(clip);
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private void OnClipboardChanged(object? sender, EventArgs e) => _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        if (IsVisible && _shelf == Shelf.Clipboard) Refresh();
    });

    /// <summary>Puts the selected item at the caret (over the selection), a snippet with its indent and cursor.</summary>
    private void Insert()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (Selected is not { } entry) return;
        Close();
        try
        {
            var span = _view.Selection.IsEmpty
                ? new SnapshotSpan(_view.Caret.Position.BufferPosition, 0)
                : _view.Selection.StreamSelectionSpan.SnapshotSpan;
            var text = entry.Text;
            var caret = text.Length;
            if (entry.Snippet is { } snippet)
            {
                var (indent, newline) = TabExpander.LayoutAt(span.Snapshot.GetText(), span.Start.Position);
                (text, caret) = snippet.Render(indent, newline);
            }

            var after = _view.TextBuffer.Replace(span, text);
            _view.Selection.Clear();
            _view.Caret.MoveTo(new SnapshotPoint(after, span.Start.Position + caret));
            ((UIElement)_view).Focus();
        }
        catch (Exception ex)
        {
            Log.Error("The Pocket could not insert the item.", ex);
        }
    }

    private void OpenSaveForm()
    {
        _saveText = _editorSelection.Length > 0 ? _editorSelection : Selected?.Text ?? "";
        if (_saveText.Trim().Length == 0) return;
        _saveCategory.ItemsSource = SnippetStore.Categories;
        _saveCategory.Text = _saveCategory.Text.Length > 0 ? _saveCategory.Text : "My queries";
        _saveName.Text = "";
        _saveDescription.Text = FirstLine(_saveText);
        _saveForm.Visibility = Visibility.Visible;
        _saveName.Focus();
    }

    private void Save()
    {
        var name = new string(_saveName.Text.Trim().Where(c => char.IsLetterOrDigit(c) || c == '_').ToArray());
        if (name.Length == 0)
        {
            _saveName.Focus();
            return;
        }

        try
        {
            SnippetStore.Save(new Snippet(name, _saveDescription.Text.Trim(), _saveText.Replace("\r\n", "\n").TrimEnd() + Snippet.CursorMarker, _saveCategory.Text.Trim()));
            Log.Info($"Saved \"{name}\" to the library.");
            _saveForm.Visibility = Visibility.Collapsed;
            _shelf = Shelf.Library;
            _search.Text = name;
            Refresh();
            _search.Focus();
        }
        catch (Exception ex)
        {
            Log.Error("The snippet could not be saved.", ex);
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

    private static string FirstLine(string text) =>
        text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";

    private static class Process
    {
        public static IntPtr MainWindowHandle() => System.Diagnostics.Process.GetCurrentProcess().MainWindowHandle;
    }
}
