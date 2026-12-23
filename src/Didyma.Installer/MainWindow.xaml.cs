using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace Didyma.Installer;

public partial class MainWindow : Window
{
    private static readonly Color Gold = Color.FromRgb(0xFF, 0xC2, 0x3D);
    private static readonly Color Violet = Color.FromRgb(0x8C, 0x7B, 0xFF);
    private static readonly Color Ink = Color.FromRgb(0xF4, 0xF1, 0xFF);

    private readonly bool _motion = SystemParameters.ClientAreaAnimation;
    private IReadOnlyList<SsmsInstall> _targets = Array.Empty<SsmsInstall>();
    private bool _uninstalling;

    /// <summary>Started by Didyma in SSMS: updates where Didyma is installed without asking, then closes.</summary>
    internal bool Updating { get; set; }


    public MainWindow()
    {
        InitializeComponent();
        Headline.Text = Strings.Tagline;
        Lead.Text = Strings.Lead;
        PerUser.Text = Strings.PerUser;
        CreditText.Text = Strings.Credit;
        RepositoryText.Text = Strings.RepositoryLink;
        WaitTitle.Text = Strings.WaitTitle;
        WaitText.Text = Strings.WaitText;
        LaunchButton.Content = Strings.Launch;
        DoneClose.Content = Strings.Close;
        RetryButton.Content = Strings.TryAgain;
        LogsButton.Content = Strings.OpenLogs;
        try
        {
            VersionText.Text = $"{Strings.Version} {Setup.PackageVersion()}  ·  MIT  ·  open source";
        }
        catch
        {
            VersionText.Text = "open source";
        }

        Loaded += async (_, _) =>
        {
            _targets = Updating ? Setup.FindSsms().Where(s => s.HasDidyma).ToList() : _targets;
            if (_targets.Count > 0) await RunAsync(uninstall: false);
            else Refresh();
        };
    }

    private void Refresh()
    {
        var targets = Setup.FindSsms();
        if (targets.Count == 0)
        {
            ShowFailure(Strings.NoSsmsTitle, Strings.NoSsmsText, canRetry: false);
            return;
        }

        ShowWelcome(targets);
    }

    /// <summary>Apart from <see cref="Refresh"/> so tools\render-setup.ps1 can show it with a sample SSMS.</summary>
    private void ShowWelcome(IReadOnlyList<SsmsInstall> targets)
    {
        _targets = targets;
        Targets.Children.Clear();
        foreach (var ssms in _targets)
        {
            Targets.Children.Add(Chip(ssms));
        }

        var installed = _targets.Any(t => t.HasDidyma);
        InstallButton.Content = ActionText(_targets.Select(t => t.DidymaVersion).FirstOrDefault(v => v is not null), Setup.PackageVersion());
        UninstallButton.Content = Strings.Uninstall;
        UninstallButton.Visibility = installed ? Visibility.Visible : Visibility.Collapsed;
        Show(Welcome);
        InstallButton.Focus();
    }

    private async void OnInstall(object sender, RoutedEventArgs e) => await RunAsync(uninstall: false);

    private async void OnUninstall(object sender, RoutedEventArgs e) => await RunAsync(uninstall: true);

    private async void OnRetry(object sender, RoutedEventArgs e) => await RunAsync(_uninstalling);

    private async Task RunAsync(bool uninstall)
    {
        _uninstalling = uninstall;
        if (Setup.SsmsIsRunning())
        {
            Show(Waiting);
            await WaitForSsmsToCloseAsync();
            if (Updating && Setup.WindowsIsClosing())
            {
                Close();
                return;
            }
        }

        WorkingTitle.Text = uninstall ? Strings.WorkingUninstall : Updating ? string.Format(Strings.WorkingUpdate, Setup.PackageVersion()) : Strings.WorkingInstall;
        Steps.Children.Clear();
        var steps = (uninstall ? new[] { Strings.StepRemove, Strings.StepReady } : new[] { Strings.StepPackage, Strings.StepRegister, Strings.StepReady })
            .Select(Step).ToList();
        steps.ForEach(s => Steps.Children.Add(s.Row));
        Bar.Width = 0;
        Show(Working);
        CloseButton.IsEnabled = false;

        try
        {
            if (!uninstall) await Mark(steps[0], 0.2, Task.Delay(500));
            foreach (var ssms in _targets)
            {
                // Another SSMS may have this version already, or a newer one: an update leaves it alone.
                if (Updating && !Setup.IsBehind(ssms)) continue;
                var work = uninstall ? Setup.UninstallAsync(ssms) : Setup.InstallAsync(ssms);
                await Mark(uninstall ? steps[0] : steps[1], 0.85, work);
            }

            await Mark(steps.Last(), 1, Task.Delay(400));
            ShowDone(uninstall);
            if (Updating) await FinishUpdateAsync();
        }
        catch (Exception ex)
        {
            ShowFailure(Strings.ErrorTitle, ex.Message, canRetry: true);
            App.EndUpdate();
        }
        finally
        {
            CloseButton.IsEnabled = true;
        }
    }

    /// <summary>Opens the SSMS that was closed for the update, if one was, and leaves a moment to read that it worked.</summary>
    private async Task FinishUpdateAsync()
    {
        DoneTitle.Text = string.Format(Strings.UpdatedTitle, Setup.PackageVersion());
        var restart = App.RestartAsked;
        DoneText.Text = restart ? Strings.UpdatedRestartText : Strings.UpdatedText;
        if (restart) Setup.Launch(_targets.FirstOrDefault(s => s.Executable.Equals(Setup.StartedBy, StringComparison.OrdinalIgnoreCase)) ?? _targets.First());
        await Task.Delay(TimeSpan.FromSeconds(5));
        Close();
    }

    /// <summary>The check draws itself and the eye lights up once.</summary>
    private void ShowDone(bool uninstall)
    {
        DoneTitle.Text = uninstall ? Strings.RemovedTitle : Strings.DoneTitle;
        DoneText.Text = uninstall ? Strings.RemovedText : Strings.DoneText;
        LaunchButton.Visibility = uninstall ? Visibility.Collapsed : Visibility.Visible;
        Show(Done);
        (uninstall ? DoneClose : LaunchButton).Focus();
        Flare();
        if (!_motion) return;
        DonePop.BeginAnimation(ScaleTransform.ScaleXProperty, Pop());
        DonePop.BeginAnimation(ScaleTransform.ScaleYProperty, Pop());
        Check.StrokeDashOffset = 7; // hidden until the stroke starts
        Check.BeginAnimation(Shape.StrokeDashOffsetProperty, new DoubleAnimation(7, 0, TimeSpan.FromMilliseconds(420))
        {
            BeginTime = TimeSpan.FromMilliseconds(180),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        });
    }

    private async Task WaitForSsmsToCloseAsync()
    {
        var dots = 0;
        while (Setup.SsmsIsRunning())
        {
            WaitDots.Text = new string('•', 1 + dots++ % 3);
            await Task.Delay(700);
        }
    }

    private void OnLaunch(object sender, RoutedEventArgs e)
    {
        try
        {
            Setup.Launch(_targets.First());
        }
        catch
        {
            // Opening SSMS is a convenience; the install itself is done.
        }

        Close();
    }

    private void OnLogs(object sender, RoutedEventArgs e) => Setup.OpenLogFolder();

    private void OnRepository(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(Strings.Repository);
        }
        catch
        {
            // No browser registered: the link stays visible in the tooltip.
        }
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private void OnDrag(object sender, MouseButtonEventArgs e)
    {
        // A link's text is a TextElement: dragging from it would swallow its click.
        if (e.ButtonState == MouseButtonState.Pressed && e.OriginalSource is not (Button or System.Windows.Documents.TextElement)) DragMove();
    }

    private void OnListOpened(object sender, EventArgs e) => Flare();

    /// <summary>The eye's light rises and settles: the artwork's only motion.</summary>
    private void Flare()
    {
        if (!_motion)
        {
            Glow.Opacity = 0.75;
            return;
        }

        Glow.BeginAnimation(OpacityProperty, new DoubleAnimationUsingKeyFrames
        {
            KeyFrames =
            {
                new EasingDoubleKeyFrame(0.95, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(200)), new CubicEase { EasingMode = EasingMode.EaseOut }),
                new EasingDoubleKeyFrame(0.3, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1800)), new CubicEase { EasingMode = EasingMode.EaseInOut }),
            },
        });
    }

    private void ShowFailure(string title, string text, bool canRetry)
    {
        ErrorTitle.Text = title;
        ErrorText.Text = text;
        RetryButton.Visibility = canRetry ? Visibility.Visible : Visibility.Collapsed;
        LogsButton.Visibility = canRetry ? Visibility.Visible : Visibility.Collapsed;
        Show(Failed);
    }

    /// <summary>Shows one step panel, sliding it in; the demo plays only while the welcome is up.</summary>
    private void Show(FrameworkElement panel)
    {
        foreach (var p in new FrameworkElement[] { Welcome, Waiting, Working, Done, Failed })
        {
            p.Visibility = p == panel ? Visibility.Visible : Visibility.Collapsed;
        }

        if (panel == Welcome) Demo.Play();
        else Demo.Stop();
        if (!_motion) return;
        var slide = new TranslateTransform(18, 0);
        panel.RenderTransform = slide;
        panel.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260)));
        slide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(18, 0, TimeSpan.FromMilliseconds(320)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }

    private sealed record StepRow(FrameworkElement Row, TextBlock Glyph, TextBlock Label);

    private StepRow Step(string text)
    {
        var glyph = new TextBlock { Text = "○", Width = 26, FontSize = 16, Foreground = new SolidColorBrush(Color.FromRgb(0x6E, 0x67, 0xA8)) };
        var label = new TextBlock { Text = text, FontSize = 15, Foreground = new SolidColorBrush(Color.FromRgb(0xA9, 0xA3, 0xD6)) };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 6) };
        row.Children.Add(glyph);
        row.Children.Add(label);
        return new StepRow(row, glyph, label);
    }

    /// <summary>Marks a step as running, waits for its work, marks it done and moves the bar to <paramref name="progress"/>.</summary>
    private async Task Mark(StepRow step, double progress, Task work)
    {
        step.Glyph.Text = "◐";
        step.Glyph.Foreground = new SolidColorBrush(Violet);
        step.Label.Foreground = new SolidColorBrush(Ink);
        if (_motion)
        {
            var spin = new RotateTransform();
            step.Glyph.RenderTransformOrigin = new Point(0.3, 0.5);
            step.Glyph.RenderTransform = spin;
            var turn = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(0.9)) { RepeatBehavior = RepeatBehavior.Forever };
            // Every frame redraws the whole see-through window: at 60 a second that took the processor time the installation needs.
            Timeline.SetDesiredFrameRate(turn, 12);
            spin.BeginAnimation(RotateTransform.AngleProperty, turn);
        }

        await work;
        step.Glyph.RenderTransform = null;
        step.Glyph.Text = "✓";
        step.Glyph.Foreground = new SolidColorBrush(Gold);
        var width = ((FrameworkElement)Bar.Parent).ActualWidth * progress;
        if (_motion) Bar.BeginAnimation(WidthProperty, new DoubleAnimation(width, TimeSpan.FromMilliseconds(450)) { EasingFunction = new CubicEase() });
        else Bar.Width = width;
    }

    /// <summary>Install, Update to 1.2.0, Repair or Go back to 1.0.0, by the version installed against the one inside.</summary>
    internal static string ActionText(string? installed, string package)
    {
        if (installed is null) return Strings.Install;
        if (!Version.TryParse(installed, out var have) || !Version.TryParse(package, out var bring)) return Strings.Repair;
        var order = have.CompareTo(bring);
        return order < 0 ? string.Format(Strings.Update, package) : order > 0 ? string.Format(Strings.Downgrade, package) : Strings.Repair;
    }

    private static UIElement Chip(SsmsInstall ssms)
    {
        var text = new TextBlock { FontSize = 12.5, Foreground = new SolidColorBrush(Ink) };
        text.Inlines.Add(new System.Windows.Documents.Run("● ") { Foreground = new SolidColorBrush(ssms.HasDidyma ? Gold : Violet) });
        text.Inlines.Add(new System.Windows.Documents.Run(ssms.Label));
        if (ssms.HasDidyma) text.Inlines.Add(new System.Windows.Documents.Run("  ·  " + string.Format(Strings.Installed, ssms.DidymaVersion)) { Foreground = new SolidColorBrush(Gold) });
        return new Border
        {
            Child = text,
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(12, 5, 12, 6),
            Margin = new Thickness(8, 0, 0, 4),
            Background = new SolidColorBrush(Color.FromArgb(0x40, 0x8C, 0x7B, 0xFF)),
        };
    }

    private static DoubleAnimationUsingKeyFrames Pop() => new()
    {
        KeyFrames =
        {
            new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)),
            new EasingDoubleKeyFrame(1.12, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(240)), new CubicEase { EasingMode = EasingMode.EaseOut }),
            new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(400))),
        },
    };
}
