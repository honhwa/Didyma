using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;

namespace Didyma.Ssms.Assistant;

/// <summary>
/// The conversation, newest at the bottom: the user's turns right-aligned in a faint bubble, the assistant's words
/// beside its mark, a card per statement it wrote or ran, and errors with a way to Settings. Follows the session's
/// entries; shows the empty state while there are none.
/// </summary>
internal sealed class ConversationView : ScrollViewer
{
    private const int SqlPreviewLines = 12, PendingLines = 20; // a 12 px Consolas line is about 15 px high
    private static readonly FontFamily Code = new("Consolas, Cascadia Mono, Courier New");

    private readonly AssistantSession _session;
    private readonly StackPanel _list = new() { Margin = new Thickness(12, 6, 12, 12) };
    private readonly Dictionary<ConversationEntry, FrameworkElement> _shown = new();
    private readonly TextBlock _thinking = new() { Text = "Thinking…", Opacity = 0.6, FontStyle = FontStyles.Italic, Margin = new Thickness(24, 8, 0, 0), Visibility = Visibility.Collapsed };
    private FrameworkElement? _empty;
    private bool _hasKey = true;

    public ConversationView(AssistantSession session)
    {
        _session = session;
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        Focusable = false;
        _list.Children.Add(_thinking);
        Content = _list;
        session.EntryAdded += Add;
        session.EntryUpdated += Update;
        ShowEmpty();
    }

    /// <summary>An example request of the empty state was clicked.</summary>
    public event Action<string>? ExampleChosen;

    /// <summary>Shows the empty state for a user with (or without) a key, while the conversation is empty.</summary>
    public void SetHasKey(bool hasKey)
    {
        if (hasKey == _hasKey) return;
        _hasKey = hasKey;
        ShowEmpty();
    }

    /// <summary>Shows "Thinking…" under the conversation while a typed message waits for its first words.</summary>
    public void SetThinking(bool thinking)
    {
        var atEnd = AtEnd();
        _thinking.Visibility = thinking ? Visibility.Visible : Visibility.Collapsed;
        if (atEnd) ScrollToEnd();
    }

    /// <summary>Empties the view for a new conversation.</summary>
    public void Clear()
    {
        foreach (var element in _shown.Values) _list.Children.Remove(element);
        _shown.Clear();
        ShowEmpty();
    }

    /// <summary><paramref name="child"/> on a faint fill of the theme's text colour, which suits every theme, high contrast included.</summary>
    internal static FrameworkElement Tinted(UIElement child, double opacity, CornerRadius radius, Thickness padding)
    {
        var fill = new Border { CornerRadius = radius, Opacity = opacity };
        fill.SetResourceReference(Border.BackgroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        var grid = new Grid();
        grid.Children.Add(fill);
        grid.Children.Add(new Border { Child = child, Padding = padding });
        return grid;
    }

    /// <summary>A rounded thumbnail of an encoded picture, <paramref name="height"/> pixels high.</summary>
    internal static FrameworkElement Thumbnail(byte[] data, double height)
    {
        var image = ImageInput.Thumbnail(data, (int)(height * 2));
        return image is null
            ? new Border { Width = height, Height = height }
            : new Border
            {
                Height = height,
                Width = height * image.PixelWidth / Math.Max(1, image.PixelHeight),
                CornerRadius = new CornerRadius(6),
                Background = new ImageBrush(image) { Stretch = Stretch.UniformToFill },
            };
    }

    /// <summary>A flat button in the theme's text colour (the accent when <paramref name="primary"/>), from Didyma's shared styles.</summary>
    internal static Button ActionButton(object content, Action click, bool primary = false, string? tip = null)
    {
        var button = new Button
        {
            Content = content,
            Style = (Style)ResultsGrid.CellViewerWindow.Styles.Value[primary ? "Primary" : "Action"],
            Padding = new Thickness(10, 3, 10, 3),
            Margin = new Thickness(0, 0, 6, 0),
            ToolTip = tip,
        };
        if (!primary) button.SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        button.Click += (_, _) => click();
        return button;
    }

    private void Add(ConversationEntry entry)
    {
        var atEnd = AtEnd();
        if (_empty is not null)
        {
            _list.Children.Remove(_empty);
            _empty = null;
        }

        var element = SafeBuild(entry);
        _shown[entry] = element;
        _list.Children.Insert(_list.Children.IndexOf(_thinking), element);
        if (atEnd) ScrollToEnd();
    }

    private void Update(ConversationEntry entry)
    {
        if (!_shown.TryGetValue(entry, out var old)) return;
        var atEnd = AtEnd();
        var focused = old.IsKeyboardFocusWithin;
        var element = SafeBuild(entry);
        // Removed, then inserted: a panel refuses a new child in a slot that still holds the old one.
        var index = _list.Children.IndexOf(old);
        _list.Children.RemoveAt(index);
        _list.Children.Insert(index, element);
        _shown[entry] = element;
        if (focused) element.Loaded += (_, _) => element.Focus(); // a card run with Enter keeps the focus
        if (atEnd) ScrollToEnd();
    }

    /// <summary>The entry's element; one that cannot be drawn shows why in its place instead of leaving the conversation stale.</summary>
    private FrameworkElement SafeBuild(ConversationEntry entry)
    {
        try
        {
            return Build(entry);
        }
        catch (Exception ex)
        {
            Log.Error("The Assistant could not show a message.", ex);
            return Error(new ConversationEntry(EntryKind.Error, "This message could not be shown: " + ex.Message));
        }
    }

    private bool AtEnd() => VerticalOffset >= ScrollableHeight - 24;

    private void ShowEmpty()
    {
        if (_shown.Count > 0) return;
        if (_empty is not null) _list.Children.Remove(_empty);
        _empty = Empty();
        _list.Children.Insert(0, _empty);
    }

    private FrameworkElement Empty()
    {
        var stack = new StackPanel { Margin = new Thickness(2, 20, 2, 0), MaxWidth = 360, HorizontalAlignment = HorizontalAlignment.Left };
        var mark = Brand.Mark(32);
        mark.HorizontalAlignment = HorizontalAlignment.Left;
        mark.Margin = new Thickness(0, 0, 0, 12);
        stack.Children.Add(mark);
        if (!_hasKey)
        {
            var add = ActionButton("Add your Gemini API key", OpenSettings, primary: true);
            add.HorizontalAlignment = HorizontalAlignment.Left;
            stack.Children.Add(add);
            return stack;
        }

        stack.Children.Add(new TextBlock
        {
            Text = "Ask for a query in your own words: the assistant finds the tables and writes the SQL into the query window.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13.5,
        });
        foreach (var example in new[]
                 {
                     "In AeroOps, get today's flight legs out of IST that haven't departed",
                     "Which passengers booked more than three flights this month?",
                 })
        {
            var button = ActionButton(new TextBlock { Text = "\u201C" + example + "\u201D", TextWrapping = TextWrapping.Wrap }, () => ExampleChosen?.Invoke(example), tip: "Put it in the box below");
            button.HorizontalAlignment = HorizontalAlignment.Left;
            button.Margin = new Thickness(0, 8, 0, 0);
            button.Padding = new Thickness(10, 6, 10, 6);
            stack.Children.Add(button);
        }

        stack.Children.Add(new TextBlock { Text = "Press Ctrl+Alt+Space to talk, or type below.", Opacity = 0.7, Margin = new Thickness(0, 14, 0, 0), TextWrapping = TextWrapping.Wrap });
        return stack;
    }

    private FrameworkElement Build(ConversationEntry entry) => entry.Kind switch
    {
        EntryKind.User => User(entry),
        EntryKind.Assistant => Assistant(entry),
        EntryKind.Action => Card(entry),
        _ => Error(entry),
    };

    private static FrameworkElement User(ConversationEntry entry)
    {
        var stack = new StackPanel();
        if (entry.Images.Count > 0)
        {
            var pictures = new WrapPanel();
            foreach (var (data, _) in entry.Images)
            {
                var thumbnail = Thumbnail(data, 64);
                thumbnail.Margin = new Thickness(0, 2, 6, 4);
                pictures.Children.Add(thumbnail);
            }

            stack.Children.Add(pictures);
        }

        if (entry.Text.Length > 0) stack.Children.Add(new TextBlock { Text = entry.Text, TextWrapping = TextWrapping.Wrap });
        var bubble = Tinted(stack, 0.09, new CornerRadius(10, 10, 3, 10), new Thickness(10, 6, 10, 7));
        bubble.HorizontalAlignment = HorizontalAlignment.Right;
        bubble.Margin = new Thickness(40, 10, 0, 2);
        return bubble;
    }

    private static FrameworkElement Assistant(ConversationEntry entry)
    {
        var line = new DockPanel { Margin = new Thickness(0, 10, 24, 2) };
        var mark = Brand.Mark(16);
        mark.VerticalAlignment = VerticalAlignment.Top;
        mark.Margin = new Thickness(0, 1, 8, 0);
        DockPanel.SetDock(mark, Dock.Left);
        line.Children.Add(mark);
        line.Children.Add(new TextBlock { Text = entry.Text, TextWrapping = TextWrapping.Wrap });
        return line;
    }

    private FrameworkElement Card(ConversationEntry entry)
    {
        var action = entry.Action!;
        var pending = action.Kind == "pending" && !entry.Running && !entry.Undone;
        var (status, detail) = entry.Undone ? ("Undone", null) : action.Kind switch
        {
            "written" => ("Written to the query window", entry.Detail),
            "pending" => (entry.Running ? "Running…" : "Ready to run", entry.Detail ?? (entry.Running ? null : "Press Run, or say yes.")),
            "ran" => ("Ran", entry.Detail),
            "not-run" when action.Text == "Not run: changes data" => ("Not run: it changes data. Press F5 to run it.", null),
            _ => ("Not run", entry.Detail),
        };

        var body = new StackPanel();
        body.Children.Add(new TextBlock { Text = status, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        // The user confirms what the card shows, so a statement waiting for Run shows whole.
        var waiting = action.Kind == "pending";
        var sql = new TextBlock { Text = Preview(action.Sql ?? "", waiting ? int.MaxValue : SqlPreviewLines), FontFamily = Code, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
        if (entry.Undone)
        {
            sql.TextDecorations = TextDecorations.Strikethrough;
            sql.Opacity = 0.6;
        }

        body.Children.Add(waiting ? StatementScroll(sql) : sql);
        if (!string.IsNullOrEmpty(detail)) body.Children.Add(new TextBlock { Text = detail, Opacity = 0.75, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });

        var buttons = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        if (pending)
        {
            buttons.Children.Add(ActionButton("Run", () => _session.Run(entry), primary: true, tip: "Run it in the query window (Enter)"));
            buttons.Children.Add(ActionButton("Not now", () => _session.NotNow(entry)));
        }

        if (!entry.Undone && (entry.UndoEdit is not null || entry.UndoStale))
        {
            var undo = ActionButton("Undo", () => _session.Undo(entry), tip: entry.UndoStale ? "Changed since; use Ctrl+Z in the editor" : "Take it back out of the query window");
            undo.IsEnabled = !entry.UndoStale;
            ToolTipService.SetShowOnDisabled(undo, true);
            buttons.Children.Add(undo);
        }

        if (action.Sql is { } text) buttons.Children.Add(ActionButton("Copy", () => Copy(text), tip: "Copy the SQL"));
        body.Children.Add(buttons);

        var card = new DockPanel { Margin = new Thickness(0, 10, 0, 2), Focusable = true };
        var rule = new Border { Width = 2, CornerRadius = new CornerRadius(1), Background = Brand.AccentBrush, Margin = new Thickness(0, 2, 10, 2) };
        DockPanel.SetDock(rule, Dock.Left);
        card.Children.Add(rule);
        card.Children.Add(body);
        if (pending)
        {
            card.KeyDown += (_, e) =>
            {
                if (e.Key != Key.Enter) return;
                _session.Run(entry);
                e.Handled = true;
            };
        }

        return card;
    }

    /// <summary>A long waiting statement scrolls inside its card; at its top or bottom the wheel scrolls the conversation on.</summary>
    private ScrollViewer StatementScroll(UIElement sql)
    {
        var scroll = new ScrollViewer { Content = sql, MaxHeight = PendingLines * 15, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false };
        scroll.PreviewMouseWheel += (_, e) =>
        {
            if (e.Delta > 0 ? scroll.VerticalOffset > 0 : scroll.VerticalOffset < scroll.ScrollableHeight) return;
            e.Handled = true;
            RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = MouseWheelEvent, Source = scroll });
        };
        return scroll;
    }

    private static FrameworkElement Error(ConversationEntry entry)
    {
        var body = new StackPanel();
        body.Children.Add(new TextBlock { Text = entry.Text, TextWrapping = TextWrapping.Wrap });
        if (entry.OffersSettings)
        {
            var settings = ActionButton("Settings", OpenSettings);
            settings.HorizontalAlignment = HorizontalAlignment.Left;
            settings.Margin = new Thickness(0, 6, 0, 0);
            body.Children.Add(settings);
        }

        var line = new DockPanel { Margin = new Thickness(0, 10, 0, 2) };
        var icon = new CrispImage { Moniker = KnownMonikers.StatusWarning, Width = 14, Height = 14, Margin = new Thickness(1, 2, 9, 0), VerticalAlignment = VerticalAlignment.Top };
        DockPanel.SetDock(icon, Dock.Left);
        line.Children.Add(icon);
        line.Children.Add(body);
        return line;
    }

    /// <summary>The Settings window, on its Assistant section.</summary>
    private static void OpenSettings()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        Options.SettingsWindow.ShowSingle("Assistant");
    }

    private static void Copy(string text)
    {
        try
        {
            Clipboard.SetText(text);
        }
        catch (COMException ex)
        {
            Log.Info("The SQL could not be copied: " + ex.Message); // another program holds the clipboard
        }
    }

    /// <summary>The first <paramref name="maxLines"/> lines of a statement; the whole of it is in the query window.</summary>
    private static string Preview(string sql, int maxLines)
    {
        var lines = sql.Replace("\r\n", "\n").Trim('\n').Split('\n');
        return lines.Length <= maxLines ? string.Join("\n", lines) : string.Join("\n", lines.Take(maxLines)) + "\n…";
    }
}
