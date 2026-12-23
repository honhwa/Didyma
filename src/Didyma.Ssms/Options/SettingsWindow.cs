using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Shell;
using Didyma.Core.Assistant.Gemini;
using Didyma.Core.Settings;
using Didyma.Ssms.Assistant;
using Didyma.Ssms.Update;
using Microsoft.VisualStudio.Shell;

namespace Didyma.Ssms.Options;

/// <summary>
/// Didyma's own settings window: sections on the left, switches on the right, a search over
/// every setting. Each change is saved at once, so there is nothing to confirm or lose.
/// A modal SSMS dialog: a modeless window loses Ctrl+A/C/V, Delete and the arrows to the SQL editor's key bindings.
/// </summary>
internal sealed class SettingsWindow : Microsoft.VisualStudio.PlatformUI.DialogWindow
{
    private static readonly Color Surface = Color.FromRgb(0x14, 0x11, 0x2E);
    private static readonly Color Sidebar = Color.FromRgb(0x0F, 0x0D, 0x24);
    private static readonly Color Line = Color.FromRgb(0x26, 0x21, 0x58);
    private static readonly Color Ink = Color.FromRgb(0xF4, 0xF1, 0xFF);
    private static readonly Color Muted = Color.FromRgb(0xA9, 0xA3, 0xD6);
    private static readonly Color Hover = Color.FromRgb(0x1D, 0x19, 0x44);

    // Measured (658 px at 105 %) plus room for layout rounding at other scales: the brand, the search box, every section, About and the footer, without the navigation scrolling.
    private const double MinFitHeight = 668;

    // The least a choice row leaves its label and note beside the segments, so neither becomes a tall narrow column.
    private const double ChoiceLabelRoom = 380;

    private static SettingsWindow? s_open;

    // Fetched once per SSMS session and shared by the voice and text model pickers; cleared when the key changes.
    private static IReadOnlyList<GeminiModel>? s_models;
    private static string? s_modelsError;
    private static bool s_modelsLoading;

    private readonly DidymaSettings _settings = UserSettings.Current.Clone();
    private readonly StackPanel _nav = new();
    private readonly StackPanel _rows = new();
    private readonly TextBlock _title = new() { FontFamily = Brand.Display, FontSize = 26, FontWeight = FontWeights.SemiBold, Foreground = Brush(Ink) };
    private readonly TextBlock _summary = new() { FontSize = 13.5, Foreground = Brush(Muted), Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };
    private readonly TextBox _search = new();
    private readonly List<(SettingItem Item, FrameworkElement Row)> _shown = new();
    private int _section;

    // What the key row says the next time it is drawn ("Saved. …"), so the redraw after a save keeps the outcome.
    private string? _keyStatus;

    /// <summary>Opens the window, or brings the open one forward.</summary>
    public static void ShowSingle() => ShowSingle(null);

    /// <summary>Opens the window at the given section's title (or where it already is, if null), or brings the open one forward.</summary>
    public static void ShowSingle(string? section)
    {
        if (s_open is { } open)
        {
            open.Activate();
            if (section is not null) open.OpenSection(section);
            return;
        }

        s_open = new SettingsWindow();
        s_open.Closed += (_, _) => s_open = null;
        if (section is not null) s_open.OpenSection(section);
        // Owned by SSMS's dialog owner (the main window, or Tools › Options when opened from there), centred on it and kept on its monitor.
        s_open.ShowModal();
    }

    private SettingsWindow()
    {
        Title = "Didyma Settings";
        // Fits a 1080p screen at 150 % scaling; at the minimum height every section, About and the footer still show.
        // It only grows wider: narrower squeezes the labels beside the wide choice buttons.
        var work = SystemParameters.WorkArea;
        Width = Math.Min(980, work.Width);
        Height = Math.Min(700, work.Height);
        MinWidth = Width;
        MinHeight = Math.Min(MinFitHeight, work.Height);
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanResize;
        Background = Brush(Surface);
        ShowInTaskbar = false;
        // Borderless without AllowsTransparency: a layered window draws text in greyscale, not ClearType.
        WindowChrome.SetWindowChrome(this, new WindowChrome { CaptionHeight = 0, ResizeBorderThickness = new Thickness(6), GlassFrameThickness = new Thickness(0), UseAeroCaptionButtons = false });
        Brand.RoundCorners(this);
        // Segoe UI for the text: Manrope's spacing breaks up on screen below 18 px. The title and the brand keep Manrope.
        FontFamily = Brand.Font;
        FontSize = 13.5;
        SnapsToDevicePixels = true;
        Brand.Apply(this, Brand.ThinScrollBar("#3A3570", "#4A4490"));
        Resources.MergedDictionaries.Add(InputStyles());
        Content = Chrome();
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Close();
            if (e.Key == Key.F && (Keyboard.Modifiers & ModifierKeys.Control) != 0) _search.Focus();
        };
        ShowSection(0);
    }

    private UIElement Chrome()
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(244) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var side = new Border { Background = Brush(Sidebar), Child = SidePanel() };
        grid.Children.Add(side);

        var content = ContentPanel();
        Grid.SetColumn(content, 1);
        grid.Children.Add(content);

        // Square and without an effect: Windows 11 rounds the window itself (RoundCorners), and an effect would turn ClearType off.
        var root = new Border
        {
            Background = Brush(Surface),
            BorderBrush = Brush(Line),
            BorderThickness = new Thickness(1),
            Child = grid,
        };
        // Only bare chrome moves the window: DragMove captures the mouse, and a switch or choice pressed under it never got its click.
        root.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed && !InsideControl(e.OriginalSource as DependencyObject)) DragMove();
        };
        return root;
    }

    /// <summary>Whether the element or a parent of it takes focus (a control, switch, choice segment or link), so it handles the mouse itself.</summary>
    private bool InsideControl(DependencyObject? element)
    {
        for (; element is not null && element != this; element = element is Visual ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element))
        {
            if (element is UIElement { Focusable: true } or ContentElement { Focusable: true }) return true;
        }

        return false;
    }

    private UIElement SidePanel()
    {
        var panel = new DockPanel { Margin = new Thickness(18, 22, 18, 18) };

        var brand = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 0, 0, 20) };
        var mark = Brand.Mark(34);
        mark.Margin = new Thickness(0, 0, 10, 0);
        brand.Children.Add(mark);
        var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        words.Children.Add(new TextBlock { Text = "Didyma", FontFamily = Brand.Display, FontSize = 19, FontWeight = FontWeights.Bold, Foreground = Brush(Ink) });
        words.Children.Add(new TextBlock { Text = "Settings", FontSize = 12, Foreground = Brush(Muted) });
        brand.Children.Add(words);
        DockPanel.SetDock(brand, Dock.Top);
        panel.Children.Add(brand);

        var search = SearchBox();
        DockPanel.SetDock(search, Dock.Top);
        panel.Children.Add(search);

        var footer = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        footer.Children.Add(new TextBlock { Text = "Changes are saved as you make them.", FontSize = 11.5, Foreground = Brush(Muted), TextWrapping = TextWrapping.Wrap });
        footer.Children.Add(new TextBlock { Text = $"Version {BuildInfo.Version}", FontSize = 11.5, Foreground = Brush(Muted), Opacity = 0.7, Margin = new Thickness(0, 4, 0, 0) });
        DockPanel.SetDock(footer, Dock.Bottom);
        panel.Children.Add(footer);

        _nav.Margin = new Thickness(0, 16, 0, 0);
        for (var i = 0; i < SettingsCatalog.Sections.Count; i++)
        {
            var index = i;
            _nav.Children.Add(NavItem(SettingsCatalog.Sections[i].Title, SettingsCatalog.Sections[i].Icon, () => ShowSection(index)));
        }

        _nav.Children.Add(NavItem(SettingsCatalog.About.Title, SettingsCatalog.About.Icon, () => ShowSection(SettingsCatalog.Sections.Count)));
        // Scrolls rather than cutting off the last sections when the window is shorter than MinFitHeight (a small screen).
        panel.Children.Add(new ScrollViewer { Content = _nav, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false });
        return panel;
    }

    private UIElement SearchBox()
    {
        _search.Background = Brushes.Transparent;
        _search.BorderThickness = new Thickness(0);
        _search.Foreground = Brush(Ink);
        _search.CaretBrush = Brush(Ink);
        _search.FontSize = 13.5;
        _search.VerticalContentAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(_search, "Search settings");
        var placeholder = new TextBlock { Text = "Search settings  (Ctrl+F)", Foreground = Brush(Muted), Opacity = 0.8, IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 0, 0) };
        _search.TextChanged += (_, _) =>
        {
            placeholder.Visibility = _search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (_search.Text.Trim().Length == 0) ShowSection(_section);
            else ShowSearch(_search.Text.Trim());
        };
        var field = new Grid();
        field.Children.Add(placeholder);
        field.Children.Add(_search);
        var icon = Glyph("M7 2.8a4.2 4.2 0 1 0 0 8.4a4.2 4.2 0 1 0 0-8.4z M10.1 10.1l3.3 3.3", Muted, 14);
        icon.Margin = new Thickness(0, 0, 8, 0);
        var row = new DockPanel();
        DockPanel.SetDock(icon, Dock.Left);
        row.Children.Add(icon);
        row.Children.Add(field);
        var box = new Border { Background = Brush(Hover), CornerRadius = new CornerRadius(8), Padding = new Thickness(9, 6, 9, 6), BorderThickness = new Thickness(1), BorderBrush = Brushes.Transparent, Child = row };
        box.IsKeyboardFocusWithinChanged += (_, e) => box.BorderBrush = (bool)e.NewValue ? Brand.AccentBrush : Brushes.Transparent;
        return box;
    }

    private UIElement ContentPanel()
    {
        var close = new Button
        {
            Content = Glyph("M4 4l8 8 M12 4l-8 8", Muted, 12),
            Width = 32,
            Height = 32,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 14, 14, 0),
            ToolTip = "Close (Esc)",
            Template = FlatButton(),
        };
        AutomationProperties.SetName(close, "Close");
        close.Click += (_, _) => Close();

        var header = new StackPanel { Margin = new Thickness(40, 30, 64, 18) };
        header.Children.Add(_title);
        header.Children.Add(_summary);
        header.Children.Add(new Border { Height = 2, Width = 56, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 14, 0, 0), Background = Brand.Stripe, CornerRadius = new CornerRadius(1) });

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _rows, Padding = new Thickness(40, 0, 40, 28), Focusable = false };
        var dock = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        dock.Children.Add(header);
        dock.Children.Add(scroll);

        var grid = new Grid();
        grid.Children.Add(dock);
        grid.Children.Add(close);
        return grid;
    }

    /// <summary>Switches to the section with this title, if there is one; otherwise does nothing.</summary>
    private void OpenSection(string title)
    {
        for (var i = 0; i < SettingsCatalog.Sections.Count; i++)
        {
            if (SettingsCatalog.Sections[i].Title == title)
            {
                ShowSection(i);
                return;
            }
        }
    }

    private void ShowSection(int index)
    {
        _section = index;
        for (var i = 0; i < _nav.Children.Count; i++) ((NavButton)_nav.Children[i]).Selected = i == index;
        _rows.Children.Clear();
        _shown.Clear();
        var about = index >= SettingsCatalog.Sections.Count;
        var section = about ? SettingsCatalog.About : SettingsCatalog.Sections[index];
        if (section.Title == "Assistant") EnsureModelsLoaded();
        _title.Text = section.Title;
        _summary.Text = section.Summary;
        if (about) _rows.Children.Add(UpdatePanel());
        foreach (var item in section.Items) AddRow(item, null);
        if (about) _rows.Children.Add(About());
        Refresh();
    }

    /// <summary>Redraws whatever is currently shown (a section or search results), after a key or model list change.</summary>
    private void RebuildCurrentView()
    {
        var query = _search.Text.Trim();
        if (query.Length > 0) ShowSearch(query);
        else ShowSection(_section);
    }

    private void ShowSearch(string text)
    {
        foreach (NavButton nav in _nav.Children) nav.Selected = false;
        _rows.Children.Clear();
        _shown.Clear();
        _title.Text = "Search";
        var matches = SettingsCatalog.Sections.Append(SettingsCatalog.About)
            .SelectMany(s => s.Items.Select(i => (Section: s, Item: i)))
            .Where(x => Contains(x.Item.Label, text) || Contains(x.Item.Note, text) || Contains(x.Section.Title, text))
            .ToList();
        _summary.Text = matches.Count == 0 ? $"Nothing matches \"{text}\"." : $"{matches.Count} setting{(matches.Count == 1 ? "" : "s")} match \"{text}\".";
        foreach (var (section, item) in matches) AddRow(item, section.Title);
        Refresh();
    }

    private static bool Contains(string? haystack, string needle) => haystack?.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;

    private void AddRow(SettingItem item, string? sectionTitle)
    {
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 24, 0) };
        if (sectionTitle is not null) text.Children.Add(new TextBlock { Text = sectionTitle, FontSize = 11, Foreground = Brand.AccentBrush, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 2) });
        text.Children.Add(new TextBlock { Text = item.Label, FontFamily = Brand.Font, FontSize = 14.5, FontWeight = FontWeights.Medium, Foreground = Brush(Ink), TextWrapping = TextWrapping.Wrap });
        if (item.Note is not null) text.Children.Add(new TextBlock { Text = item.Note, FontSize = 12.5, Foreground = Brush(Muted), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) });

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(text);
        if (item.Kind == SettingKind.Text)
        {
            // A line of text needs the row's width: it goes under the label.
            text.Children.Add(TextFor(item));
        }
        else if (item.Kind == SettingKind.ApiKey)
        {
            text.Children.Add(ApiKeyFor(item));
        }
        else if (item.Kind == SettingKind.Model)
        {
            text.Children.Add(ModelFor(item));
        }
        else if (item.Kind == SettingKind.Note)
        {
            // Informational text only; the label and note above are the whole row.
        }
        else
        {
            var control = item.Kind switch
            {
                SettingKind.Toggle => (FrameworkElement)ToggleFor(item),
                SettingKind.Choice => ChoiceFor(item),
                _ => NumberFor(item),
            };
            control.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(control, 1);
            grid.Children.Add(control);
            if (item.Kind == SettingKind.Choice)
            {
                // Choices that would squeeze the label into a narrow column go on their own line under it.
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                grid.SizeChanged += (_, e) =>
                {
                    if (!e.WidthChanged) return;
                    control.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    var below = grid.ActualWidth - control.DesiredSize.Width < ChoiceLabelRoom;
                    Grid.SetColumn(control, below ? 0 : 1);
                    Grid.SetRow(control, below ? 1 : 0);
                    control.HorizontalAlignment = HorizontalAlignment.Left;
                    control.Margin = below ? new Thickness(-6, 10, 0, 0) : new Thickness(0); // the segments' own 6 px lead
                };
            }
        }

        // A dependent setting sits indented under its parent with a rule beside it (not in search results).
        var nested = item.Parent is not null && sectionTitle is null && !item.Parent.StartsWith("!", StringComparison.Ordinal);
        var row = new Border
        {
            Child = grid,
            Padding = new Thickness(nested ? 16 : 0, 15, 0, 15),
            Margin = new Thickness(nested ? 18 : 0, 0, 0, 0),
            BorderBrush = Brush(Line),
            BorderThickness = new Thickness(nested ? 2 : 0, _rows.Children.Count == 0 ? 0 : 1, 0, 0),
        };
        _rows.Children.Add(row);
        _shown.Add((item, row));
    }

    private Switch ToggleFor(SettingItem item)
    {
        var toggle = new Switch((bool)Get(item.Property));
        AutomationProperties.SetName(toggle, item.Label);
        toggle.Toggled += on =>
        {
            Set(item.Property, on);
            Refresh();
        };
        return toggle;
    }

    private FrameworkElement NumberFor(SettingItem item)
    {
        var box = new TextBox
        {
            Text = Convert.ToString(Get(item.Property), CultureInfo.InvariantCulture),
            Width = 64,
            Padding = new Thickness(6, 4, 6, 4),
            TextAlignment = TextAlignment.Right,
            Background = Brush(Hover),
            Foreground = Brush(Ink),
            CaretBrush = Brush(Ink),
            BorderBrush = Brush(Line),
            BorderThickness = new Thickness(1),
            FontSize = 14,
        };
        AutomationProperties.SetName(box, item.Label);
        void Commit()
        {
            if (int.TryParse(box.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)) Set(item.Property, value);
            // The setting clamps out-of-range values; show what it kept.
            box.Text = Convert.ToString(Get(item.Property), CultureInfo.InvariantCulture);
        }

        box.LostKeyboardFocus += (_, _) => Commit();
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) Commit();
        };
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(box);
        if (item.Unit is not null) panel.Children.Add(new TextBlock { Text = item.Unit, Foreground = Brush(Muted), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), MinWidth = 34 });
        return panel;
    }

    /// <summary>Segmented buttons, one per value; the chosen one is violet.</summary>
    private FrameworkElement ChoiceFor(SettingItem item)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        var buttons = new List<Border>();
        var type = typeof(DidymaSettings).GetProperty(item.Property)!.PropertyType;
        foreach (var (value, label) in item.Choices ?? Array.Empty<(string, string)>())
        {
            var button = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 5, 12, 5),
                Margin = new Thickness(6, 0, 0, 0),
                Cursor = Cursors.Hand,
                Focusable = true,
                Tag = value,
                BorderThickness = new Thickness(1.5),
                Child = new TextBlock { Text = label, Foreground = Brush(Ink), FontSize = 12.5 },
            };
            AutomationProperties.SetName(button, $"{item.Label}: {label}");
            void Choose()
            {
                Set(item.Property, Enum.Parse(type, value));
                Paint();
            }

            button.MouseLeftButtonUp += (_, e) =>
            {
                button.Focus();
                Choose();
                e.Handled = true;
            };
            button.KeyDown += (_, e) =>
            {
                if (e.Key is Key.Space or Key.Enter)
                {
                    Choose();
                    e.Handled = true;
                }
            };
            button.GotKeyboardFocus += (_, _) => button.BorderBrush = new SolidColorBrush(Brand.Gold);
            button.LostKeyboardFocus += (_, _) => button.BorderBrush = Brushes.Transparent;
            buttons.Add(button);
            panel.Children.Add(button);
        }

        void Paint()
        {
            var chosen = Get(item.Property).ToString();
            foreach (var b in buttons) b.Background = (string)b.Tag == chosen ? Brand.AccentBrush : Brush(Hover);
        }

        Paint();
        return panel;
    }

    /// <summary>A line of text in a code font, saved when it loses focus or on Enter.</summary>
    private FrameworkElement TextFor(SettingItem item)
    {
        var box = new TextBox
        {
            Text = (string)Get(item.Property),
            Margin = new Thickness(0, 10, 0, 0),
            Padding = new Thickness(8, 6, 8, 6),
            Background = Brush(Hover),
            Foreground = Brush(Ink),
            CaretBrush = Brush(Ink),
            BorderBrush = Brush(Line),
            BorderThickness = new Thickness(1),
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 13,
        };
        AutomationProperties.SetName(box, item.Label);
        box.LostKeyboardFocus += (_, _) => Set(item.Property, box.Text.Trim());
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) Set(item.Property, box.Text.Trim());
        };
        return box;
    }

    /// <summary>
    /// The key as a password box, with Show, Test, Save and Remove. Only Save (or Enter) stores it, and only once it works;
    /// saved as DPAPI in <see cref="AssistantKey"/>, never in settings.ini.
    /// </summary>
    private FrameworkElement ApiKeyFor(SettingItem item)
    {
        var passwordBox = new PasswordBox
        {
            Padding = new Thickness(8, 6, 8, 6),
            Background = Brush(Hover),
            Foreground = Brush(Ink),
            CaretBrush = Brush(Ink),
            BorderBrush = Brush(Line),
            BorderThickness = new Thickness(1),
            FontSize = 13,
        };
        var textBox = new TextBox
        {
            Padding = new Thickness(8, 6, 8, 6),
            Background = Brush(Hover),
            Foreground = Brush(Ink),
            CaretBrush = Brush(Ink),
            BorderBrush = Brush(Line),
            BorderThickness = new Thickness(1),
            FontSize = 13,
            Visibility = Visibility.Collapsed,
        };
        AutomationProperties.SetName(passwordBox, item.Label);
        AutomationProperties.SetName(textBox, item.Label);

        var status = new TextBlock { FontSize = 12.5, Foreground = Brush(Muted), Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };
        status.Text = _keyStatus ?? (AssistantKey.Exists ? "A key is stored for your Windows user." : "");
        _keyStatus = null;

        string CurrentKey() => (textBox.Visibility == Visibility.Visible ? textBox.Text : passwordBox.Password).Trim();

        var show = SmallButton("Show");
        show.Click += (_, _) =>
        {
            if (textBox.Visibility == Visibility.Visible)
            {
                passwordBox.Password = textBox.Text;
                textBox.Visibility = Visibility.Collapsed;
                passwordBox.Visibility = Visibility.Visible;
                show.Content = "Show";
            }
            else
            {
                textBox.Text = passwordBox.Password;
                passwordBox.Visibility = Visibility.Collapsed;
                textBox.Visibility = Visibility.Visible;
                show.Content = "Hide";
            }
        };

        var test = SmallButton("Test");
        var save = SmallButton("Save");

        // Lists the key's models off the UI thread (which proves the key works); on success runs worked, otherwise shows the error.
        void Check(string key, Action<IReadOnlyList<GeminiModel>> worked)
        {
            test.IsEnabled = save.IsEnabled = false;
            status.Text = "Checking the key…";
            _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                IReadOnlyList<GeminiModel>? models = null;
                var error = "";
                try
                {
                    models = await GeminiModels.ListAsync(Web.Client, key, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                }
                finally
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    test.IsEnabled = save.IsEnabled = true;
                }

                if (models is null) status.Text = error;
                else worked(models);
            });
        }

        test.Click += (_, _) =>
        {
            // Stores nothing. An empty box tests the stored key, so Test still works right after opening Settings.
            var typed = CurrentKey();
            var key = typed.Length > 0 ? typed : AssistantKey.Load() ?? "";
            if (key.Length == 0)
            {
                status.Text = "Enter a key first.";
                return;
            }

            Check(key, models => status.Text = typed.Length > 0
                ? $"Key works: {models.Count} models. Press Save to keep it."
                : $"Stored key works: {models.Count} models.");
        };

        // Stores the typed key only after it works; a failing key stores nothing.
        void Save()
        {
            if (!save.IsEnabled) return; // a check is already running
            var key = CurrentKey();
            if (key.Length == 0)
            {
                status.Text = "Enter a key first.";
                return;
            }

            Check(key, models =>
            {
                try
                {
                    AssistantKey.Save(key);
                }
                catch (Exception ex)
                {
                    status.Text = ex.Message;
                    return;
                }

                // The check already fetched this key's models: the pickers fill from them without a second request.
                s_models = models;
                s_modelsError = null;
                _keyStatus = $"Saved. Key works: {models.Count} models.";
                RebuildCurrentView();
            });
        }

        save.Click += (_, _) => Save();
        passwordBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) Save();
        };
        textBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) Save();
        };

        var remove = SmallButton("Remove");
        remove.Click += (_, _) =>
        {
            AssistantKey.Remove();
            s_models = null;
            s_modelsError = null;
            RebuildCurrentView();
        };

        var field = new Grid();
        field.Children.Add(passwordBox);
        field.Children.Add(textBox);

        var row = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(remove, Dock.Right);
        DockPanel.SetDock(save, Dock.Right);
        DockPanel.SetDock(test, Dock.Right);
        DockPanel.SetDock(show, Dock.Right);
        row.Children.Add(remove);
        row.Children.Add(save);
        row.Children.Add(test);
        row.Children.Add(show);
        row.Children.Add(field);

        var panel = new StackPanel();
        panel.Children.Add(row);
        panel.Children.Add(status);
        return panel;
    }

    /// <summary>
    /// The voice or text model picker: an editable combo of "Display name · id", filled from the key's models
    /// (fetched once per session, shared by both pickers), or just the current id without a key.
    /// </summary>
    private FrameworkElement ModelFor(SettingItem item)
    {
        var isVoice = item.Property == nameof(DidymaSettings.AssistantVoiceModel);
        var currentId = (string)Get(item.Property);

        var available = s_models is null ? Array.Empty<GeminiModel>() : (isVoice ? GeminiModels.ForVoice(s_models) : GeminiModels.ForText(s_models));
        var entries = available.Select(GeminiModels.Format).ToList();
        if (!entries.Any(e => GeminiModels.ParseId(e) == currentId)) entries.Insert(0, currentId);

        var combo = new ComboBox
        {
            IsEditable = true,
            Background = Brush(Hover),
            Foreground = Brush(Ink),
            BorderBrush = Brush(Line),
            BorderThickness = new Thickness(1),
            FontSize = 13.5,
            ItemsSource = entries,
            Text = entries.FirstOrDefault(e => GeminiModels.ParseId(e) == currentId) ?? currentId,
        };
        AutomationProperties.SetName(combo, item.Label);

        void Commit()
        {
            var id = GeminiModels.ParseId(combo.Text);
            if (id.Length > 0) Set(item.Property, id);
        }

        combo.LostKeyboardFocus += (_, _) => Commit();
        combo.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) Commit();
        };

        var refresh = SmallButton("Refresh");
        refresh.IsEnabled = !s_modelsLoading;
        refresh.Click += (_, _) =>
        {
            if (!AssistantKey.Exists)
            {
                s_modelsError = "Add your Gemini API key first.";
                RebuildCurrentView();
                return;
            }

            // Same loading guard as EnsureModelsLoaded, and the cache is left alone until the new fetch
            // succeeds, so a failed refresh still leaves the pickers showing the last good model list.
            if (s_modelsLoading) return;
            FetchModels();
            RebuildCurrentView();
        };

        var row = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(refresh, Dock.Right);
        row.Children.Add(refresh);
        row.Children.Add(combo);

        var panel = new StackPanel();
        panel.Children.Add(row);
        var message = s_modelsLoading ? "Loading models…" : s_modelsError;
        if (!string.IsNullOrEmpty(message)) panel.Children.Add(new TextBlock { Text = message, FontSize = 12.5, Foreground = Brush(Muted), Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap });
        return panel;
    }

    /// <summary>Starts fetching the model list when a key exists, none is cached yet and no fetch is already running.</summary>
    private static void EnsureModelsLoaded()
    {
        if (!AssistantKey.Exists || s_models is not null || s_modelsLoading) return;
        FetchModels();
    }

    /// <summary>
    /// Fetches the model list in the background and re-renders whatever Settings window is open when it
    /// finishes (static, not the instance that started the fetch: the window may have been closed and
    /// reopened meanwhile, and a closed one is simply not redrawn).
    /// </summary>
    private static void FetchModels()
    {
        var key = AssistantKey.Load();
        if (key is null) return;
        s_modelsLoading = true;
        s_modelsError = null;
        _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
        {
            try
            {
                s_models = await GeminiModels.ListAsync(Web.Client, key, CancellationToken.None);
            }
            catch (GeminiException ex)
            {
                s_modelsError = ex.Message;
            }
            catch (Exception ex)
            {
                s_modelsError = ex.Message;
            }
            finally
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                s_modelsLoading = false;
            }

            s_open?.RebuildCurrentView();
        });
    }

    private static Button SmallButton(string text) => new()
    {
        Content = text,
        Padding = new Thickness(12, 5, 12, 5),
        Margin = new Thickness(8, 0, 0, 0),
        Foreground = Brush(Ink),
        Background = Brush(Hover),
        BorderBrush = Brush(Line),
        BorderThickness = new Thickness(1),
        FontSize = 12.5,
        Cursor = Cursors.Hand,
        Template = FlatButton(),
    };

    /// <summary>Greys out every row whose parent switch says it does not apply.</summary>
    private void Refresh()
    {
        foreach (var (item, row) in _shown)
        {
            var enabled = item.Parent is not { } parent ||
                          (parent.StartsWith("!", StringComparison.Ordinal) ? !(bool)Get(parent.Substring(1)) : (bool)Get(parent));
            row.IsEnabled = enabled;
            row.Opacity = enabled ? 1 : 0.4;
        }
    }

    /// <summary>This version, whether there is a newer one, and a button for what comes next: look, download, restart.</summary>
    private UIElement UpdatePanel()
    {
        var text = Paragraph("");
        text.Foreground = Brush(Ink);
        Button button = null!;
        void Paint()
        {
            var newer = Updater.Newer?.Version;
            text.Text = $"Didyma {BuildInfo.Version}. " +
                (newer is null ? Updater.Checked ? "This is the newest version." : "" :
                Updater.Ready ? $"Version {newer} is downloaded and installs when you close SSMS." : $"Version {newer} is available.");
            button.Content = newer is null ? "Check for updates" : Updater.Ready ? "Restart SSMS now" : $"Update to {newer}";
        }

        button = ActionButton("", () => _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
        {
            if (Updater.Ready)
            {
                Close();
                Updater.Restart();
                return;
            }

            button.IsEnabled = false;
            text.Text = Updater.Newer is null ? "Looking for a newer version…" : "Downloading…";
            try
            {
                if (Updater.Newer is null) await Updater.CheckAsync();
                else await Updater.DownloadAsync(asked: true);
                Paint();
            }
            catch (Exception ex)
            {
                Log.Error("The update failed.", ex);
                text.Text = "That did not work: " + ex.Message;
            }

            button.IsEnabled = true;
        }));
        button.HorizontalAlignment = HorizontalAlignment.Left;
        Paint();
        var panel = new StackPanel { Margin = new Thickness(0, 4, 0, 8) };
        panel.Children.Add(text);
        panel.Children.Add(button);
        return panel;
    }

    private UIElement About()
    {
        var panel = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
        panel.Children.Add(Paragraph($"Developed by {Brand.Author}. Free and open source under the MIT license."));
        panel.Children.Add(Paragraph("Didyma reads only the catalog and code of the servers your query windows and, for SQL Search, Object Explorer are connected to, with your own credentials. Nothing leaves your machine, except what you send to Gemini from the Assistant; see Settings › Assistant."));
        panel.Children.Add(Paragraph("Settings: " + UserSettings.FilePath));
        panel.Children.Add(Paragraph("Snippets: " + SnippetStore.Folder));

        var buttons = new WrapPanel { Margin = new Thickness(0, 18, 0, 0) };
        buttons.Children.Add(ActionButton("Open on GitHub", () => Process.Start(Brand.Repository)));
        buttons.Children.Add(ActionButton("Release notes", () => Process.Start(Brand.Repository + "/releases")));
        buttons.Children.Add(ActionButton("Open snippets folder", () =>
        {
            SnippetStore.EnsureFolder();
            Process.Start("explorer.exe", "\"" + SnippetStore.Folder + "\"");
        }));
        buttons.Children.Add(ActionButton("Open settings folder", () =>
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(UserSettings.FilePath)!);
            Process.Start("explorer.exe", "\"" + System.IO.Path.GetDirectoryName(UserSettings.FilePath) + "\"");
        }));
        buttons.Children.Add(ActionButton("Restore all defaults", () =>
        {
            UserSettings.Save(new DidymaSettings());
            Close();
            _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                // Reopens once this modal window has finished closing, not nested inside it.
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(alwaysYield: true);
                ShowSingle();
            });
        }));
        panel.Children.Add(buttons);
        return panel;
    }

    private TextBlock Paragraph(string text) =>
        new() { Text = text, FontSize = 13.5, Foreground = Brush(Muted), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10), LineHeight = 20 };

    private static Button ActionButton(string text, Action action)
    {
        var button = new Button
        {
            Content = text,
            Padding = new Thickness(16, 8, 16, 8),
            Margin = new Thickness(0, 0, 10, 10),
            Foreground = Brush(Ink),
            Background = Brush(Hover),
            BorderBrush = Brush(Line),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            Template = FlatButton(),
        };
        button.Click += (_, _) =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Log.Error($"'{text}' failed.", ex);
            }
        };
        return button;
    }

    /// <summary>
    /// Dark templates for every text box, password box and drop-down in the window, in place of the light system ones:
    /// a violet border on keyboard focus, violet selection, and a dark list with readable items.
    /// </summary>
    private static ResourceDictionary InputStyles() => (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(
        "<ResourceDictionary xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>" +
        "<ControlTemplate x:Key='Field' TargetType='Control'>" +
        "<Border Name='Back' Background='{TemplateBinding Background}' BorderBrush='{TemplateBinding BorderBrush}' BorderThickness='{TemplateBinding BorderThickness}' CornerRadius='6'>" +
        "<ScrollViewer Name='PART_ContentHost' Focusable='False' HorizontalScrollBarVisibility='Hidden' VerticalScrollBarVisibility='Hidden'/></Border>" +
        "<ControlTemplate.Triggers>" +
        "<Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Back' Property='BorderBrush' Value='#3A3570'/></Trigger>" +
        "<Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='Back' Property='BorderBrush' Value='#8C7BFF'/></Trigger>" +
        "<Trigger Property='IsEnabled' Value='False'><Setter TargetName='Back' Property='Opacity' Value='0.5'/></Trigger>" +
        "</ControlTemplate.Triggers></ControlTemplate>" +
        "<Style TargetType='TextBox'><Setter Property='SelectionBrush' Value='#8C7BFF'/><Setter Property='Template' Value='{StaticResource Field}'/></Style>" +
        "<Style TargetType='PasswordBox'><Setter Property='SelectionBrush' Value='#8C7BFF'/><Setter Property='Template' Value='{StaticResource Field}'/></Style>" +
        "<Style TargetType='ComboBox'>" +
        "<Setter Property='MaxDropDownHeight' Value='280'/>" +
        "<Setter Property='ItemContainerStyle'><Setter.Value><Style TargetType='ComboBoxItem'>" +
        "<Setter Property='Foreground' Value='#F4F1FF'/><Setter Property='Padding' Value='8,5'/>" +
        "<Setter Property='Template'><Setter.Value><ControlTemplate TargetType='ComboBoxItem'>" +
        "<Border Name='Back' Background='Transparent' CornerRadius='4' Padding='{TemplateBinding Padding}'><ContentPresenter/></Border>" +
        "<ControlTemplate.Triggers>" +
        "<Trigger Property='IsSelected' Value='True'><Setter TargetName='Back' Property='Background' Value='#362E7E'/></Trigger>" +
        "<Trigger Property='IsHighlighted' Value='True'><Setter TargetName='Back' Property='Background' Value='#2A2462'/></Trigger>" +
        "</ControlTemplate.Triggers></ControlTemplate></Setter.Value></Setter></Style></Setter.Value></Setter>" +
        "<Setter Property='Template'><Setter.Value><ControlTemplate TargetType='ComboBox'>" +
        "<Grid Name='Root'>" +
        "<ToggleButton Name='Toggle' Focusable='False' ClickMode='Press' Background='{TemplateBinding Background}' BorderBrush='{TemplateBinding BorderBrush}' BorderThickness='{TemplateBinding BorderThickness}'" +
        " IsChecked='{Binding IsDropDownOpen, Mode=TwoWay, RelativeSource={RelativeSource TemplatedParent}}'>" +
        "<ToggleButton.Template><ControlTemplate TargetType='ToggleButton'>" +
        "<Border Background='{TemplateBinding Background}' BorderBrush='{TemplateBinding BorderBrush}' BorderThickness='{TemplateBinding BorderThickness}' CornerRadius='6'>" +
        "<Path Data='M0,0 L4,4 L8,0' Stroke='#A9A3D6' StrokeThickness='1.5' StrokeStartLineCap='Round' StrokeEndLineCap='Round' StrokeLineJoin='Round' HorizontalAlignment='Right' VerticalAlignment='Center' Margin='0,0,11,0'/>" +
        "</Border></ControlTemplate></ToggleButton.Template></ToggleButton>" +
        "<ContentPresenter Name='Selected' IsHitTestVisible='False' Content='{TemplateBinding SelectionBoxItem}' ContentTemplate='{TemplateBinding SelectionBoxItemTemplate}' Margin='10,6,30,6' VerticalAlignment='Center'/>" +
        "<TextBox Name='PART_EditableTextBox' Visibility='Hidden' Margin='1,1,28,1' Padding='7,5,2,5' Background='Transparent' BorderThickness='0' VerticalContentAlignment='Center'" +
        " Foreground='{TemplateBinding Foreground}' CaretBrush='#8C7BFF' SelectionBrush='#8C7BFF' IsReadOnly='{Binding IsReadOnly, RelativeSource={RelativeSource TemplatedParent}}'/>" +
        "<Popup Name='PART_Popup' Placement='Bottom' VerticalOffset='2' Focusable='False' AllowsTransparency='False' IsOpen='{Binding IsDropDownOpen, Mode=TwoWay, RelativeSource={RelativeSource TemplatedParent}}'>" +
        "<Border Background='#1D1944' BorderBrush='#3A3570' BorderThickness='1' MaxHeight='{TemplateBinding MaxDropDownHeight}' MinWidth='{Binding ActualWidth, ElementName=Root}'>" +
        "<ScrollViewer Padding='3' VerticalScrollBarVisibility='Auto'><ItemsPresenter KeyboardNavigation.DirectionalNavigation='Contained'/></ScrollViewer>" +
        "</Border></Popup></Grid>" +
        "<ControlTemplate.Triggers>" +
        "<Trigger Property='IsEditable' Value='True'><Setter TargetName='PART_EditableTextBox' Property='Visibility' Value='Visible'/><Setter TargetName='Selected' Property='Visibility' Value='Hidden'/></Trigger>" +
        "<Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Toggle' Property='BorderBrush' Value='#3A3570'/></Trigger>" +
        "<Trigger Property='IsKeyboardFocusWithin' Value='True'><Setter TargetName='Toggle' Property='BorderBrush' Value='#8C7BFF'/></Trigger>" +
        "<Trigger Property='IsEnabled' Value='False'><Setter TargetName='Root' Property='Opacity' Value='0.5'/></Trigger>" +
        "</ControlTemplate.Triggers></ControlTemplate></Setter.Value></Setter></Style>" +
        "</ResourceDictionary>");

    /// <summary>A border that shows its content, lightens on hover and shows keyboard focus.</summary>
    private static ControlTemplate FlatButton()
    {
        var border = new FrameworkElementFactory(typeof(Border), "Back");
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        border.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        border.SetBinding(Border.BorderBrushProperty, new System.Windows.Data.Binding("BorderBrush") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        border.SetBinding(Border.BorderThicknessProperty, new System.Windows.Data.Binding("BorderThickness") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        border.SetBinding(Border.PaddingProperty, new System.Windows.Data.Binding("Padding") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetBinding(HorizontalAlignmentProperty, new System.Windows.Data.Binding("HorizontalContentAlignment") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        content.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(content);
        var template = new ControlTemplate(typeof(Button)) { VisualTree = border };
        var hover = new Trigger { Property = IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(Color.FromRgb(0x2A, 0x24, 0x62)), "Back"));
        template.Triggers.Add(hover);
        var focus = new Trigger { Property = IsKeyboardFocusedProperty, Value = true };
        focus.Setters.Add(new Setter(Border.BorderBrushProperty, new SolidColorBrush(Brand.Gold), "Back"));
        template.Triggers.Add(focus);
        return template;
    }

    private NavButton NavItem(string text, string icon, Action select)
    {
        var item = new NavButton(text, icon);
        item.Click += (_, _) =>
        {
            _search.Text = "";
            select();
        };
        return item;
    }

    private object Get(string property) => typeof(DidymaSettings).GetProperty(property)!.GetValue(_settings)!;

    private void Set(string property, object value)
    {
        typeof(DidymaSettings).GetProperty(property)!.SetValue(_settings, value);
        UserSettings.Save(_settings);
    }

    internal static SolidColorBrush Brush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    internal static System.Windows.Shapes.Path Glyph(string data, Color color, double size) => new()
    {
        Data = Geometry.Parse(data),
        Stroke = Brush(color),
        StrokeThickness = 1.5,
        StrokeStartLineCap = PenLineCap.Round,
        StrokeEndLineCap = PenLineCap.Round,
        StrokeLineJoin = PenLineJoin.Round,
        Width = size,
        Height = size,
        Stretch = Stretch.Uniform,
        VerticalAlignment = VerticalAlignment.Center,
    };

    /// <summary>A section in the navigation: icon and title, a gold bar and a lighter background when selected.</summary>
    private sealed class NavButton : Button
    {
        private readonly Border _bar = new() { Width = 3, CornerRadius = new CornerRadius(2), Background = new SolidColorBrush(Brand.Gold), Margin = new Thickness(0, 1, 10, 1), Opacity = 0 };

        public NavButton(string text, string icon)
        {
            var row = new DockPanel();
            DockPanel.SetDock(_bar, Dock.Left);
            row.Children.Add(_bar);
            var glyph = Glyph(icon, Muted, 16);
            glyph.Margin = new Thickness(0, 0, 12, 0);
            DockPanel.SetDock(glyph, Dock.Left);
            row.Children.Add(glyph);
            row.Children.Add(new TextBlock { Text = text, FontFamily = Brand.Font, FontSize = 14, Foreground = Brush(Ink), VerticalAlignment = VerticalAlignment.Center });
            Content = row;
            HorizontalContentAlignment = HorizontalAlignment.Stretch;
            Padding = new Thickness(0, 8, 8, 8);
            Margin = new Thickness(0, 0, 0, 2);
            Background = Brushes.Transparent;
            BorderBrush = Brushes.Transparent;
            BorderThickness = new Thickness(1);
            Cursor = Cursors.Hand;
            Template = FlatButton();
            AutomationProperties.SetName(this, text);
        }

        public bool Selected
        {
            set
            {
                _bar.Opacity = value ? 1 : 0;
                Background = value ? Brush(Color.FromRgb(0x22, 0x1D, 0x50)) : Brushes.Transparent;
            }
        }
    }

    /// <summary>An on/off switch: a pill with a sliding knob, violet when on. Space or Enter toggles it.</summary>
    private sealed class Switch : Border
    {
        private readonly Border _knob = new() { Width = 18, Height = 18, CornerRadius = new CornerRadius(9), Background = Brushes.White, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(3, 0, 0, 0) };
        private readonly TranslateTransform _move = new();
        private bool _on;

        public Switch(bool on)
        {
            Width = 44;
            Height = 24;
            CornerRadius = new CornerRadius(12);
            BorderThickness = new Thickness(1.5);
            BorderBrush = Brushes.Transparent;
            Focusable = true;
            Cursor = Cursors.Hand;
            _knob.RenderTransform = _move;
            Child = _knob;
            Apply(on, animate: false);
            MouseLeftButtonUp += (_, e) =>
            {
                Focus();
                Flip();
                e.Handled = true;
            };
            KeyDown += (_, e) =>
            {
                if (e.Key is Key.Space or Key.Enter)
                {
                    Flip();
                    e.Handled = true;
                }
            };
            GotKeyboardFocus += (_, _) => BorderBrush = new SolidColorBrush(Brand.Gold);
            LostKeyboardFocus += (_, _) => BorderBrush = Brushes.Transparent;
        }

        public event Action<bool>? Toggled;

        private void Flip()
        {
            Apply(!_on, animate: true);
            Toggled?.Invoke(_on);
        }

        private void Apply(bool on, bool animate)
        {
            _on = on;
            Background = on ? Brand.AccentBrush : Brush(Color.FromRgb(0x3A, 0x35, 0x70));
            var x = on ? 20 : 0;
            if (animate && SystemParameters.ClientAreaAnimation)
            {
                _move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(x, TimeSpan.FromMilliseconds(140)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            }
            else
            {
                _move.BeginAnimation(TranslateTransform.XProperty, null);
                _move.X = x;
            }
        }
    }
}
