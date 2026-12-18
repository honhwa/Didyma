using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Didyma.Ssms.Options;
using Didyma.Ssms.Pocket;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace Didyma.Ssms.Assistant;

/// <summary>Didyma › Assistant: talk, type or paste a picture, and the assistant writes (and, when asked, runs) SQL in the query window.</summary>
// A new id (it was 80cc9b69-…) so SSMS, which remembers each window's last place, docks it at its new default once.
[Guid("403a6304-7357-45eb-8275-50a3f71f929a")]
public sealed class AssistantWindow : ToolWindowPane
{
    private readonly AssistantControl _control = new();

    public AssistantWindow() : base(null)
    {
        Caption = "Assistant";
        Content = _control;
    }

    /// <summary>Didyma › Assistant shows the window; the talk key shows it without taking focus from the editor and starts or stops talking.</summary>
    internal static void Show(AsyncPackage package, bool talk)
    {
#pragma warning disable VSSDK007 // fire and forget: failures are logged
        _ = package.JoinableTaskFactory.RunAsync(async () =>
        {
            try
            {
                var pane = await package.FindToolWindowAsync(typeof(AssistantWindow), 0, true, package.DisposalToken);
                await package.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
                if (pane is not AssistantWindow { Frame: IVsWindowFrame frame } window) return;
                ErrorHandler.ThrowOnFailure(talk ? frame.ShowNoActivate() : frame.Show());
                if (talk) window._control.ToggleTalk();
            }
            catch (Exception ex)
            {
                Log.Error("The Assistant window could not be opened.", ex);
            }
        });
#pragma warning restore VSSDK007
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _control.Session.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>
/// The Assistant's face: a header with the voice session's state, the query window it acts on, the models and a
/// mute toggle; the conversation; and an input box with the mic. Enter sends, Shift+Enter starts a new line,
/// Ctrl+V or a drop attaches a picture, Esc turns voice mode off and stops speaking.
/// </summary>
internal sealed class AssistantControl : UserControl
{
    private const string Xmlns = "xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'";

    // Transparent until hovered or focused: header icons and the More menu's items.
    private static readonly ControlTemplate Flat = (ControlTemplate)XamlReader.Parse($@"
<ControlTemplate {Xmlns} TargetType='Button'>
  <Grid Background='Transparent'>
    <Border x:Name='Fill' CornerRadius='4' Background='{{TemplateBinding Foreground}}' Opacity='0' />
    <ContentPresenter Margin='{{TemplateBinding Padding}}' HorizontalAlignment='{{TemplateBinding HorizontalContentAlignment}}' VerticalAlignment='Center' />
  </Grid>
  <ControlTemplate.Triggers>
    <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Fill' Property='Opacity' Value='0.12' /></Trigger>
    <Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='Fill' Property='Opacity' Value='0.16' /></Trigger>
  </ControlTemplate.Triggers>
</ControlTemplate>");

    private static readonly ControlTemplate Bare = (ControlTemplate)XamlReader.Parse($"<ControlTemplate {Xmlns} TargetType='Button'><ContentPresenter /></ControlTemplate>");

    private const string SpeakerGlyph = "M2,6 H5 L9,2.5 V13.5 L5,10 H2 Z";
    private const string WavesGlyph = "M11,5.5 Q13,8 11,10.5 M12.8,3.5 Q16,8 12.8,12.5";
    private const string MutedGlyph = "M11.5,6 L15.5,10 M15.5,6 L11.5,10";
    private const string TalkTip = "Talk (Ctrl+Alt+Space): voice mode, the assistant answers when you pause";

    private readonly ConversationView _view;
    private readonly Ellipse _dot = new() { Width = 8, Height = 8, StrokeThickness = 1.2, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 1, 7, 0) };
    private readonly TextBlock _state = new() { FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _where = new() { Opacity = 0.75, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(12, 0, 8, 0) };
    private readonly TextBlock _models = new() { FontSize = 11, Opacity = 0.6, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0) };
    private readonly Path _waves = new() { Data = Geometry.Parse(WavesGlyph), StrokeThickness = 1.4, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
    private readonly Popup _menu = new() { StaysOpen = false, Placement = PlacementMode.Bottom, AllowsTransparency = true };
    private readonly TextBox _input = new()
    {
        AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinLines = 1, MaxLines = 6, BorderThickness = new Thickness(0),
        Background = Brushes.Transparent, Padding = new Thickness(2, 6, 2, 6), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalContentAlignment = VerticalAlignment.Center,
    };
    private readonly TextBlock _placeholder = new() { Text = "Type, paste a picture, or press Ctrl+Alt+Space to talk", Opacity = 0.5, IsHitTestVisible = false, Margin = new Thickness(5, 6, 2, 6), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private readonly WrapPanel _attachments = new() { Margin = new Thickness(8, 8, 8, 0), Visibility = Visibility.Collapsed };
    private readonly List<(byte[] Data, string Mime)> _pictures = new();
    private readonly Ellipse _ring = new() { Width = 34, Height = 34, StrokeThickness = 2, Stroke = Brand.AccentBrush, Opacity = 0, RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new ScaleTransform(1, 1), IsHitTestVisible = false };
    private readonly Ellipse _face = new() { Width = 30, Height = 30, Fill = Brushes.Transparent };
    private readonly Path _micBody = new() { Data = Geometry.Parse("M8,1.5 A2.6,2.6 0 0 1 10.6,4.1 V7.9 A2.6,2.6 0 0 1 5.4,7.9 V4.1 A2.6,2.6 0 0 1 8,1.5 Z") };
    private readonly Path _micStand = new() { Data = Geometry.Parse("M3.6,7.6 A4.4,4.4 0 0 0 12.4,7.6 M8,12 V14.5"), StrokeThickness = 1.4, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
    private readonly Button _mic;

    public AssistantControl()
    {
        Session = new AssistantSession();
        _view = new ConversationView(Session);
        FontFamily = Brand.Font;
        FontSize = 12.5;
        Brand.Apply(this);
        SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        // Lets the warning icon follow a dark theme instead of staying dark.
        SetResourceReference(ImageThemingUtilities.ImageBackgroundColorProperty, EnvironmentColors.ToolWindowBackgroundColorKey);
        _mic = new Button { Template = Bare, Content = MicFace(), Cursor = Cursors.Hand, ToolTip = TalkTip, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(4, 0, 5, 3) };
        AutomationProperties.SetName(_mic, "Talk");
        _mic.Click += (_, _) => ToggleTalk();

        var root = new DockPanel();
        var header = Header();
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        var input = Input();
        DockPanel.SetDock(input, Dock.Bottom);
        root.Children.Add(input);
        root.Children.Add(_view);
        Content = root;

        Session.StateChanged += OnStateChanged;
        Session.EntryAdded += _ => OnEntryAdded();
        Session.LevelChanged += ShowLevel;
        _view.ExampleChosen += example =>
        {
            _input.Text = example;
            _input.CaretIndex = example.Length;
            _input.Focus();
        };
        EditorTracker.FocusChanged += RefreshHeader;
        IsVisibleChanged += (_, _) =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (IsVisible)
            {
                RefreshHeader();
                CheckKey();
            }
            else
            {
                // A hidden panel never keeps the microphone on, nor talks on.
                if (Session.Listening) Session.ToggleTalk();
                Session.StopSpeaking();
            }
        };
        IsKeyboardFocusWithinChanged += (_, _) =>
        {
            if (IsKeyboardFocusWithin) CheckKey();
        };
        MouseEnter += (_, _) => CheckKey(); // back from Settings with a new key

        PreviewKeyDown += OnPreviewKeyDown;
        _input.PreviewKeyDown += OnInputKeyDown;
        _input.TextChanged += (_, _) => _placeholder.Visibility = _input.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        CommandManager.AddPreviewExecutedHandler(_input, (_, e) =>
        {
            if (e.Command == ApplicationCommands.Paste && PastePicture()) e.Handled = true;
        });
        AllowDrop = true;
        PreviewDragOver += (_, e) =>
        {
            if (!ImageInput.Has(e.Data)) return;
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        };
        PreviewDrop += (_, e) =>
        {
            if (!ImageInput.Has(e.Data)) return;
            Attach(e.Data);
            e.Handled = true;
        };
        OnStateChanged();
    }

    public AssistantSession Session { get; }

    /// <summary>Starts or stops talking; pictures waiting in the input go with a talk that starts, before the user's words.</summary>
    internal void ToggleTalk()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var pictures = Session.Listening ? null : _pictures.ToList();
        if (pictures is { Count: > 0 })
        {
            _pictures.Clear();
            ShowPictures();
        }

        Session.ToggleTalk(pictures);
    }

    private UIElement Header()
    {
        var more = HeaderButton(new TextBlock { Text = "\u22EF", FontSize = 15, Margin = new Thickness(0, -3, 0, 0) }, "More", () => _menu.IsOpen = true);
        var mute = HeaderButton(SpeakerGlyphElement(), "Speak answers", ToggleSpeak);
        _menu.PlacementTarget = more;
        _menu.Child = Menu();

        var top = new DockPanel();
        DockPanel.SetDock(more, Dock.Right);
        DockPanel.SetDock(mute, Dock.Right);
        top.Children.Add(more);
        top.Children.Add(mute);
        top.Children.Add(_menu);
        top.Children.Add(_dot);
        top.Children.Add(_state);
        top.Children.Add(_where);

        var panel = new StackPanel { Margin = new Thickness(12, 7, 8, 7) };
        panel.Children.Add(top);
        panel.Children.Add(_models);
        var line = new Border { Height = 1 };
        line.SetResourceReference(Border.BackgroundProperty, EnvironmentColors.ToolWindowBorderBrushKey);
        var header = new DockPanel();
        DockPanel.SetDock(line, Dock.Bottom);
        header.Children.Add(line);
        header.Children.Add(panel);
        return header;
    }

    private Button HeaderButton(UIElement content, string name, Action click)
    {
        var button = new Button { Template = Flat, Content = content, Padding = new Thickness(5, 3, 5, 3), Margin = new Thickness(2, 0, 0, 0), Cursor = Cursors.Hand, ToolTip = name, HorizontalContentAlignment = HorizontalAlignment.Center };
        button.SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        AutomationProperties.SetName(button, name);
        button.Click += (_, _) => click();
        return button;
    }

    private UIElement Menu()
    {
        var items = new StackPanel { Margin = new Thickness(4) };
        foreach (var (text, action) in new (string, Action)[] { ("New conversation", NewConversation), ("Settings", () => SettingsWindow.ShowSingle("Assistant")) })
        {
            var item = new Button { Template = Flat, Content = text, Padding = new Thickness(10, 5, 24, 5), HorizontalContentAlignment = HorizontalAlignment.Left, Cursor = Cursors.Hand };
            item.SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
            item.Click += (_, _) =>
            {
                _menu.IsOpen = false;
                action();
            };
            items.Children.Add(item);
        }

        var border = new Border { Child = items, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), MinWidth = 160 };
        border.SetResourceReference(Border.BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        border.SetResourceReference(Border.BorderBrushProperty, EnvironmentColors.ToolWindowBorderBrushKey);
        border.SetResourceReference(TextElement.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        TextElement.SetFontFamily(border, Brand.Font);
        return border;
    }

    private UIElement Input()
    {
        _input.SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        _input.SetResourceReference(TextBoxBase.CaretBrushProperty, EnvironmentColors.ToolWindowTextBrushKey);
        AutomationProperties.SetName(_input, "Message to the assistant");
        var text = new Grid();
        text.Children.Add(_placeholder);
        text.Children.Add(_input);

        var row = new DockPanel { Margin = new Thickness(6, 2, 2, 2) };
        DockPanel.SetDock(_mic, Dock.Right);
        row.Children.Add(_mic);
        row.Children.Add(text);
        var box = new DockPanel();
        DockPanel.SetDock(_attachments, Dock.Top);
        box.Children.Add(_attachments);
        box.Children.Add(row);

        var frame = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Child = ConversationView.Tinted(box, 0.04, new CornerRadius(7), new Thickness(0)) };
        frame.SetResourceReference(Border.BorderBrushProperty, EnvironmentColors.ToolWindowBorderBrushKey);
        return new Border { Child = frame, Margin = new Thickness(10, 6, 10, 10) };
    }

    private UIElement MicFace()
    {
        _face.SetResourceReference(Shape.StrokeProperty, EnvironmentColors.ToolWindowTextBrushKey);
        var glyph = new Canvas { Width = 16, Height = 16 };
        glyph.Children.Add(_micBody);
        glyph.Children.Add(_micStand);
        var face = new Grid { Width = 40, Height = 40 };
        face.Children.Add(_ring);
        face.Children.Add(_face);
        face.Children.Add(new Viewbox { Width = 16, Height = 16, Child = glyph, IsHitTestVisible = false });
        return face;
    }

    private UIElement SpeakerGlyphElement()
    {
        var body = new Path { Data = Geometry.Parse(SpeakerGlyph) };
        body.SetResourceReference(Shape.FillProperty, EnvironmentColors.ToolWindowTextBrushKey);
        _waves.SetResourceReference(Shape.StrokeProperty, EnvironmentColors.ToolWindowTextBrushKey);
        var canvas = new Canvas { Width = 16, Height = 16 };
        canvas.Children.Add(body);
        canvas.Children.Add(_waves);
        return new Viewbox { Width = 14, Height = 14, Child = canvas };
    }

    private void OnStateChanged()
    {
        var state = Session.State;
        _state.Text = state.ToString();
        _dot.BeginAnimation(OpacityProperty, null);
        _dot.Opacity = 1;
        if (state == SessionState.Off)
        {
            _dot.Fill = Brushes.Transparent;
            _dot.SetResourceReference(Shape.StrokeProperty, EnvironmentColors.ToolWindowTextBrushKey);
        }
        else if (state == SessionState.Listening)
        {
            _dot.Fill = _dot.Stroke = Brand.AccentBrush;
        }
        else
        {
            _dot.SetResourceReference(Shape.FillProperty, EnvironmentColors.ToolWindowTextBrushKey);
            _dot.SetResourceReference(Shape.StrokeProperty, EnvironmentColors.ToolWindowTextBrushKey);
            if (state == SessionState.Connecting) Pulse(_dot, OpacityProperty, 1, 0.3, 0.8);
        }

        // The mic: filled with the accent while it listens, a calm ring pulsing out while the assistant speaks.
        var listening = Session.Listening;
        _face.Fill = listening ? Brand.AccentBrush : Brushes.Transparent;
        _face.StrokeThickness = listening ? 0 : 1.2;
        _face.Opacity = listening && state == SessionState.Connecting ? 0.7 : listening ? 1 : 0.55;
        if (listening)
        {
            _micBody.Fill = _micStand.Stroke = Brushes.White;
        }
        else
        {
            _micBody.SetResourceReference(Shape.FillProperty, EnvironmentColors.ToolWindowTextBrushKey);
            _micStand.SetResourceReference(Shape.StrokeProperty, EnvironmentColors.ToolWindowTextBrushKey);
        }

        var scale = (ScaleTransform)_ring.RenderTransform;
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        scale.ScaleX = scale.ScaleY = 1;
        _ring.BeginAnimation(OpacityProperty, null);
        _ring.Opacity = listening ? 0.45 : 0;
        if (state == SessionState.Speaking)
        {
            if (SystemParameters.ClientAreaAnimation)
            {
                Pulse(scale, ScaleTransform.ScaleXProperty, 1, 1.3, 1.4, repeatOnly: true);
                Pulse(scale, ScaleTransform.ScaleYProperty, 1, 1.3, 1.4, repeatOnly: true);
                Pulse(_ring, OpacityProperty, 0.55, 0, 1.4, repeatOnly: true);
            }
            else
            {
                _ring.Opacity = 0.45; // reduced motion: a still ring
                scale.ScaleX = scale.ScaleY = 1.15;
            }
        }

        _mic.ToolTip = listening ? "Voice mode is on: just talk, and pause when you are done. Press again (Ctrl+Alt+Space) or Esc to turn it off" : TalkTip;
        ShowThinking();
    }

    private void OnEntryAdded()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        RefreshHeader(); // a USE may have moved the window to another database
        ShowThinking();
    }

    private void ShowThinking() => _view.SetThinking(Session.Busy && Session.Entries.LastOrDefault()?.Kind is not EntryKind.Assistant);

    /// <summary>The ring grows with the voice: the square root lifts quiet speech, which sits around 0.02–0.1.</summary>
    private void ShowLevel(double level)
    {
        if (!Session.Listening || Session.State == SessionState.Speaking) return; // the ring pulses with the answer then
        var size = 1 + Math.Min(1, Math.Sqrt(level) * 2.2) * 0.4;
        var scale = (ScaleTransform)_ring.RenderTransform;
        var grow = new DoubleAnimation(size, TimeSpan.FromMilliseconds(90));
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
    }

    private static void Pulse(IAnimatable target, DependencyProperty property, double from, double to, double seconds, bool repeatOnly = false) =>
        target.BeginAnimation(property, new DoubleAnimation(from, to, TimeSpan.FromSeconds(seconds))
        {
            AutoReverse = !repeatOnly,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseOut },
        });

    private void RefreshHeader()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (!IsVisible) return; // caught up when it shows
        var settings = UserSettings.Current;
        _models.Text = $"Voice {settings.AssistantVoiceModel}, text {settings.AssistantTextModel}";
        _waves.Data = Geometry.Parse(settings.AssistantSpeak ? WavesGlyph : MutedGlyph);
        _where.Text = "No query window";
        if (EditorTracker.LastFocused is not { } view || QueryWindows.FrameOf(view) is not { } frame || QueryWindows.Window(frame) is not { } window) return;
        if (QueryWindows.Connection(window) is not { } info)
        {
            _where.Text = "Not connected";
            return;
        }

        var database = QueryWindows.Database(info);
        _where.Text = database.Length > 0 ? $"{database} on {info.ServerName}" : info.ServerName;
    }

    private void ToggleSpeak()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var settings = UserSettings.Current.Clone();
        settings.AssistantSpeak = !settings.AssistantSpeak;
        UserSettings.Save(settings);
        if (!settings.AssistantSpeak) Session.StopSpeaking();
        RefreshHeader();
    }

    private void NewConversation()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        Session.NewConversation();
        _view.Clear();
        _pictures.Clear();
        ShowPictures();
        _input.Focus();
    }

    /// <summary>Whether a key is stored, read off the UI thread (it is decrypted to tell).</summary>
    private void CheckKey() => _ = Task.Run(() =>
    {
        var hasKey = AssistantKey.Exists;
        Dispatcher.Post(() => _view.SetHasKey(hasKey));
    });

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (e.Key != Key.Escape || !(Session.Listening || Session.State == SessionState.Speaking)) return;
        if (Session.Listening) Session.ToggleTalk();
        Session.StopSpeaking();
        e.Handled = true;
    }

    private void OnInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
        {
            Send();
            e.Handled = true;
        }
        else if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control && PastePicture())
        {
            e.Handled = true;
        }
    }

    private void Send()
    {
        if (Session.Busy || (_input.Text.Trim().Length == 0 && _pictures.Count == 0)) return;
        var pictures = _pictures.ToList();
        var text = _input.Text;
        _input.Clear();
        _pictures.Clear();
        ShowPictures();
        _ = Session.SendTextAsync(text, pictures);
    }

    /// <summary>
    /// Attaches the clipboard's picture, if it holds one and no text; otherwise lets the text box paste the text
    /// (cells copied from Excel come with a picture of themselves beside their text).
    /// </summary>
    private bool PastePicture()
    {
        try
        {
            var data = Clipboard.GetDataObject();
            if (data is null || data.GetDataPresent(DataFormats.UnicodeText) || data.GetDataPresent(DataFormats.Text) || !ImageInput.Has(data)) return false;
            Attach(data);
            return true;
        }
        catch (COMException)
        {
            return false; // another program holds the clipboard
        }
    }

    private void Attach(IDataObject data)
    {
        var sources = ImageInput.Take(data);
        if (sources.Count == 0) return;
        _ = Task.Run(() =>
        {
            var pictures = new List<(byte[] Data, string Mime)>();
            try
            {
                pictures.AddRange(sources.Select(ImageInput.Encode).Where(p => p is not null).Select(p => p!.Value));
            }
            catch (Exception ex)
            {
                Log.Error("A picture could not be read.", ex);
            }

            Dispatcher.Post(() =>
            {
                if (pictures.Count < sources.Count) Session.Notice("Could not read the picture.");
                if (pictures.Count == 0) return;
                // Never sent at once: they wait, removable, for the next typed message or the next talk.
                _pictures.AddRange(pictures);
                ShowPictures();
            });
        });
    }

    private void ShowPictures()
    {
        _attachments.Children.Clear();
        foreach (var picture in _pictures)
        {
            var remove = new Button { Template = Flat, Content = "\u2715", FontSize = 10, Padding = new Thickness(4, 1, 4, 1), Cursor = Cursors.Hand, ToolTip = "Remove" };
            remove.SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
            AutomationProperties.SetName(remove, "Remove picture");
            remove.Click += (_, _) =>
            {
                _pictures.Remove(picture);
                ShowPictures();
            };
            var backdrop = new Border { Child = remove, CornerRadius = new CornerRadius(4), Margin = new Thickness(2), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top };
            backdrop.SetResourceReference(Border.BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
            var tile = new Grid { Margin = new Thickness(0, 0, 6, 0) };
            tile.Children.Add(ConversationView.Thumbnail(picture.Data, 44));
            tile.Children.Add(backdrop);
            _attachments.Children.Add(tile);
        }

        _attachments.Visibility = _pictures.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
