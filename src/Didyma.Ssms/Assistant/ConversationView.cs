using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Didyma.Core.Assistant;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;

namespace Didyma.Ssms.Assistant;

/// <summary>
/// The conversation, newest at the bottom: the user's turns right-aligned in a faint bubble; each assistant turn as
/// one message beside its mark, thinking dots until its first words or step, its words (simple Markdown) and its tool
/// steps in order, with a card under a step for each statement it wrote or ran; and errors with a way to Settings.
/// Follows the session's entries; shows the empty state while there are none.
/// </summary>
internal sealed class ConversationView : ScrollViewer
{
    private const int SqlPreviewLines = 12, PendingLines = 20; // a 12 px Consolas line is about 15 px high
    private static readonly FontFamily Code = new("Consolas, Cascadia Mono, Courier New");
    private static readonly Brush CodeFill = Frozen(new SolidColorBrush(Color.FromArgb(0x2A, 0x80, 0x80, 0x80)));
    private static readonly Brush FailedBrush = Frozen(new SolidColorBrush(Color.FromRgb(0xE5, 0x53, 0x4B)));

    private readonly AssistantSession _session;
    private readonly StackPanel _list = new() { Margin = new Thickness(12, 6, 12, 12) };
    private readonly Dictionary<ConversationEntry, FrameworkElement> _shown = new();
    private FrameworkElement? _empty;
    private bool _hasKey = true;

    public ConversationView(AssistantSession session)
    {
        _session = session;
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        Focusable = false;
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
        _list.Children.Add(element);
        if (atEnd) ScrollToEnd();
    }

    private void Update(ConversationEntry entry)
    {
        if (!_shown.TryGetValue(entry, out var old)) return;
        var atEnd = AtEnd();
        var focused = old.IsKeyboardFocusWithin ? FocusedCard() : null;
        var element = SafeBuild(entry);
        // Removed, then inserted: a panel refuses a new child in a slot that still holds the old one.
        var index = _list.Children.IndexOf(old);
        _list.Children.RemoveAt(index);
        _list.Children.Insert(index, element);
        _shown[entry] = element;
        if (focused is not null) element.Loaded += (_, _) => Find(element, focused)?.Focus(); // a card run with Enter keeps the focus
        if (atEnd) ScrollToEnd();
    }

    /// <summary>The card that holds the keyboard focus (a card keeps its entry in its Tag); null when none does.</summary>
    private static ConversationEntry? FocusedCard()
    {
        for (var element = Keyboard.FocusedElement as DependencyObject; element is not null; element = VisualTreeHelper.GetParent(element))
        {
            if (element is FrameworkElement { Tag: ConversationEntry card }) return card;
        }

        return null;
    }

    /// <summary>The element under <paramref name="root"/> that shows <paramref name="card"/>.</summary>
    private static FrameworkElement? Find(DependencyObject root, ConversationEntry card)
    {
        if (root is FrameworkElement { Tag: ConversationEntry shown } element && shown == card) return element;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            if (Find(VisualTreeHelper.GetChild(root, i), card) is { } found) return found;
        }

        return null;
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

        stack.Children.Add(new TextBlock { Text = "Press Ctrl+Alt+Space to talk; the assistant answers when you pause. Or type below.", Opacity = 0.7, Margin = new Thickness(0, 14, 0, 0), TextWrapping = TextWrapping.Wrap });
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

    /// <summary>One assistant turn: its words and steps in order, each step's cards under it, and dots while it thinks.</summary>
    private FrameworkElement Assistant(ConversationEntry entry)
    {
        var body = new StackPanel();
        foreach (var part in entry.Parts)
        {
            if (part.Tool is null)
            {
                if (part.Text.Trim().Length > 0) body.Children.Add(Spaced(Words(part.Text), body));
                continue;
            }

            body.Children.Add(Spaced(Step(part), body));
            foreach (var card in part.Cards) body.Children.Add(Card(card));
        }

        // Thinking: nothing shown yet, or a step just ended and the model goes on.
        if (entry.Streaming && (entry.Parts.Count == 0 || entry.Parts[entry.Parts.Count - 1] is { Tool: not null, Succeeded: not null })) body.Children.Add(Spaced(Thinking(), body));
        if (body.Children.Count == 0) return new Border(); // a voice answer that brought no words

        var line = new DockPanel { Margin = new Thickness(0, 10, 4, 2) };
        var mark = Brand.Mark(16);
        mark.VerticalAlignment = VerticalAlignment.Top;
        mark.Margin = new Thickness(0, 1, 8, 0);
        DockPanel.SetDock(mark, Dock.Left);
        line.Children.Add(mark);
        line.Children.Add(body);
        return line;
    }

    /// <summary><paramref name="element"/> with a gap above it, unless it comes first in <paramref name="panel"/>.</summary>
    private static FrameworkElement Spaced(FrameworkElement element, Panel panel)
    {
        if (panel.Children.Count > 0) element.Margin = new Thickness(0, 6, 0, 0);
        return element;
    }

    /// <summary>Words in the little Markdown the assistant writes: paragraphs, bullet and numbered items, and code blocks.</summary>
    private FrameworkElement Words(string text)
    {
        var stack = new StackPanel();
        MarkdownBlock? previous = null;
        foreach (var block in ChatMarkdown.Parse(text))
        {
            var element = block.Kind switch
            {
                MarkdownBlockKind.Code => CodeBlock(block.Text),
                MarkdownBlockKind.Bullet => Item("\u2022", block.Text),
                MarkdownBlockKind.Numbered => Item(block.Number.ToString(CultureInfo.CurrentCulture) + ".", block.Text),
                _ => Inline(block.Text),
            };
            // Items of one list sit close together.
            var list = previous is { Kind: MarkdownBlockKind.Bullet or MarkdownBlockKind.Numbered } && block.Kind == previous.Kind;
            if (previous is not null) element.Margin = new Thickness(0, list ? 2 : 6, 0, 0);
            stack.Children.Add(element);
            previous = block;
        }

        return stack;
    }

    /// <summary>A paragraph or item's text, its line breaks kept, **bold** and `code` drawn as such.</summary>
    private static TextBlock Inline(string text)
    {
        var block = new TextBlock { TextWrapping = TextWrapping.Wrap };
        foreach (var span in ChatMarkdown.Inlines(text))
        {
            var run = new Run(span.Text);
            if (span.Bold) run.FontWeight = FontWeights.SemiBold;
            if (span.Code)
            {
                run.FontFamily = Code;
                run.Background = CodeFill;
            }

            block.Inlines.Add(run);
        }

        return block;
    }

    private static FrameworkElement Item(string marker, string text)
    {
        var item = new DockPanel();
        var bullet = new TextBlock { Text = marker, MinWidth = 16, Margin = new Thickness(2, 0, 4, 0) };
        DockPanel.SetDock(bullet, Dock.Left);
        item.Children.Add(bullet);
        item.Children.Add(Inline(text));
        return item;
    }

    /// <summary>A code block: monospace, selectable, with Copy; the wheel over it scrolls the conversation.</summary>
    private FrameworkElement CodeBlock(string code)
    {
        var box = new TextBox
        {
            Text = code, IsReadOnly = true, FontFamily = Code, FontSize = 12, TextWrapping = TextWrapping.Wrap, BorderThickness = new Thickness(0),
            Background = Brushes.Transparent, Padding = new Thickness(0), VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        box.SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        box.SetResourceReference(TextBoxBase.CaretBrushProperty, EnvironmentColors.ToolWindowTextBrushKey);
        AutomationProperties.SetName(box, "Code");
        box.PreviewMouseWheel += (_, e) =>
        {
            e.Handled = true;
            RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = MouseWheelEvent, Source = box });
        };
        var copy = ActionButton("Copy", () => Copy(code), tip: "Copy the code");
        copy.Padding = new Thickness(8, 1, 8, 1);
        copy.Margin = new Thickness(8, 0, 0, 0);
        copy.VerticalAlignment = VerticalAlignment.Top;
        var panel = new DockPanel();
        DockPanel.SetDock(copy, Dock.Right);
        panel.Children.Add(copy);
        panel.Children.Add(box);
        return Tinted(panel, 0.06, new CornerRadius(6), new Thickness(8, 6, 6, 6));
    }

    /// <summary>A tool step: a spinner while it runs, then a check or a cross, and what it does or did.</summary>
    private static FrameworkElement Step(TurnPart step)
    {
        var row = new DockPanel();
        var icon = step.Succeeded is null ? Spinner() : new TextBlock
        {
            Text = step.Succeeded == true ? "\u2713" : "\u2715",
            FontWeight = FontWeights.Bold,
            Foreground = step.Succeeded == true ? Brand.AccentBrush : FailedBrush,
            Width = 14,
            Margin = new Thickness(0, 0, 6, 0),
            TextAlignment = TextAlignment.Center,
        };
        DockPanel.SetDock(icon, Dock.Left);
        row.Children.Add(icon);
        var label = new TextBlock { Text = step.Label, Opacity = 0.75, FontSize = 12, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        if (step.Error is { } error) label.Inlines.Add(new Run(" \u00B7 " + error) { FontStyle = FontStyles.Italic });
        AutomationProperties.SetName(row, step.Label + (step.Succeeded switch { null => ", running", true => ", done", false => ", failed" }));
        row.Children.Add(label);
        return row;
    }

    /// <summary>A small turning arc; still when the system asks for less motion.</summary>
    private static FrameworkElement Spinner()
    {
        var rotate = new RotateTransform();
        var arc = new Path
        {
            Data = Geometry.Parse("M6,1 A5,5 0 1 1 1,6"), Stroke = Brand.AccentBrush, StrokeThickness = 1.6, StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round, Width = 12, Height = 12, RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = rotate,
        };
        if (SystemParameters.ClientAreaAnimation) rotate.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromSeconds(0.9)) { RepeatBehavior = RepeatBehavior.Forever });
        return new Border { Child = arc, Width = 14, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
    }

    /// <summary>Three dots that pulse in turn, and the word, while the assistant thinks.</summary>
    private static FrameworkElement Thinking()
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        for (var i = 0; i < 3; i++)
        {
            var dot = new Ellipse { Width = 6, Height = 6, Margin = new Thickness(0, 0, 4, 0), Opacity = 0.4, VerticalAlignment = VerticalAlignment.Center };
            dot.SetResourceReference(Shape.FillProperty, EnvironmentColors.ToolWindowTextBrushKey);
            if (SystemParameters.ClientAreaAnimation)
            {
                dot.BeginAnimation(OpacityProperty, new DoubleAnimation(0.2, 0.9, TimeSpan.FromSeconds(0.45))
                {
                    AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, BeginTime = TimeSpan.FromSeconds(i * 0.15),
                });
            }

            panel.Children.Add(dot);
        }

        panel.Children.Add(new TextBlock { Text = "Thinking\u2026", Opacity = 0.6, FontSize = 12, Margin = new Thickness(4, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        AutomationProperties.SetName(panel, "Thinking");
        return panel;
    }

    private FrameworkElement Card(ConversationEntry entry)
    {
        var action = entry.Action!;
        var pending = action.Kind == "pending" && !entry.Running && !entry.Undone;
        var cleared = string.IsNullOrWhiteSpace(action.Sql);
        var (status, detail) = entry.Undone ? ("Undone", null) : action.Kind switch
        {
            "written" when cleared => ("Cleared the query window", entry.Detail),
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

        if (!cleared) body.Children.Add(waiting ? StatementScroll(sql) : sql);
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

        if (action.Sql is { } text && !cleared) buttons.Children.Add(ActionButton("Copy", () => Copy(text), tip: "Copy the SQL"));
        if (buttons.Children.Count > 0) body.Children.Add(buttons);

        var card = new DockPanel { Margin = new Thickness(0, 8, 0, 2), Focusable = true, Tag = entry };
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

    private static Brush Frozen(Brush brush)
    {
        brush.Freeze();
        return brush;
    }
}
