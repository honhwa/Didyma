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
using System.Windows.Threading;

namespace Didyma.Installer;

public partial class MainWindow : Window
{
    private static readonly Color Gold = Color.FromRgb(0xFF, 0xC2, 0x3D);
    private static readonly Color Violet = Color.FromRgb(0x8C, 0x7B, 0xFF);
    private static readonly Color Ink = Color.FromRgb(0xF4, 0xF1, 0xFF);

    private readonly bool _motion = SystemParameters.ClientAreaAnimation;
    private readonly Random _random = new(7);
    private IReadOnlyList<SsmsInstall> _targets = Array.Empty<SsmsInstall>();
    private bool _uninstalling;

    public MainWindow()
    {
        InitializeComponent();
        Tagline.Text = Strings.Tagline;
        WelcomeTitle.Text = Strings.WelcomeTitle;
        WelcomeText.Text = Strings.WelcomeText;
        Features.ItemsSource = Strings.Features.Select(Feature).ToList();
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

        Loaded += (_, _) =>
        {
            DrawStars();
            if (_motion) ((Storyboard)Resources["Alive"]).Begin(this, true);
            Refresh();
        };
    }

    private void Refresh()
    {
        _targets = Setup.FindSsms();
        if (_targets.Count == 0)
        {
            ShowFailure(Strings.NoSsmsTitle, Strings.NoSsmsText, canRetry: false);
            return;
        }

        Targets.Children.Clear();
        foreach (var ssms in _targets)
        {
            Targets.Children.Add(Chip(ssms));
        }

        var installed = _targets.Any(t => t.HasDidyma);
        InstallButton.Content = installed ? Strings.Repair : Strings.Install;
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
        }

        WorkingTitle.Text = uninstall ? Strings.WorkingUninstall : Strings.WorkingInstall;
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
                var work = uninstall ? Setup.UninstallAsync(ssms) : Setup.InstallAsync(ssms);
                await Mark(uninstall ? steps[0] : steps[1], 0.85, work);
            }

            await Mark(steps.Last(), 1, Task.Delay(400));
            DoneTitle.Text = uninstall ? Strings.RemovedTitle : Strings.DoneTitle;
            DoneText.Text = uninstall ? Strings.RemovedText : Strings.DoneText;
            LaunchButton.Visibility = uninstall ? Visibility.Collapsed : Visibility.Visible;
            Show(Done);
            Celebrate();
            (uninstall ? DoneClose : LaunchButton).Focus();
        }
        catch (Exception ex)
        {
            ShowFailure(Strings.ErrorTitle, ex.Message, canRetry: true);
        }
        finally
        {
            CloseButton.IsEnabled = true;
        }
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

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private void OnDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed && e.OriginalSource is not Button) DragMove();
    }

    private void ShowFailure(string title, string text, bool canRetry)
    {
        ErrorTitle.Text = title;
        ErrorText.Text = text;
        RetryButton.Visibility = canRetry ? Visibility.Visible : Visibility.Collapsed;
        LogsButton.Visibility = canRetry ? Visibility.Visible : Visibility.Collapsed;
        Show(Failed);
    }

    /// <summary>Shows one step panel, sliding it in.</summary>
    private void Show(FrameworkElement panel)
    {
        foreach (var p in new FrameworkElement[] { Welcome, Waiting, Working, Done, Failed })
        {
            p.Visibility = p == panel ? Visibility.Visible : Visibility.Collapsed;
        }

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
            spin.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromSeconds(0.9)) { RepeatBehavior = RepeatBehavior.Forever });
        }

        await work;
        step.Glyph.RenderTransform = null;
        step.Glyph.Text = "✓";
        step.Glyph.Foreground = new SolidColorBrush(Gold);
        var width = ((FrameworkElement)Bar.Parent).ActualWidth * progress;
        if (_motion) Bar.BeginAnimation(WidthProperty, new DoubleAnimation(width, TimeSpan.FromMilliseconds(450)) { EasingFunction = new CubicEase() });
        else Bar.Width = width;
    }

    private UIElement Feature(string text)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 0, 3) };
        row.Children.Add(new Ellipse { Width = 7, Height = 7, Fill = new SolidColorBrush(Gold), Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(new TextBlock { Text = text, FontSize = 14, Foreground = new SolidColorBrush(Ink) });
        return row;
    }

    private static UIElement Chip(SsmsInstall ssms)
    {
        var text = new TextBlock { FontSize = 12.5, Foreground = new SolidColorBrush(Ink) };
        text.Inlines.Add(new System.Windows.Documents.Run("● ") { Foreground = new SolidColorBrush(ssms.HasDidyma ? Gold : Violet) });
        text.Inlines.Add(new System.Windows.Documents.Run(ssms.Label));
        if (ssms.HasDidyma) text.Inlines.Add(new System.Windows.Documents.Run("  ·  " + Strings.Installed) { Foreground = new SolidColorBrush(Gold) });
        return new Border
        {
            Child = text,
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(12, 5, 12, 6),
            Margin = new Thickness(0, 0, 8, 8),
            Background = new SolidColorBrush(Color.FromArgb(0x40, 0x8C, 0x7B, 0xFF)),
        };
    }

    /// <summary>A quiet starfield; a few stars twinkle.</summary>
    private void DrawStars()
    {
        for (var i = 0; i < 70; i++)
        {
            var size = _random.NextDouble() < 0.85 ? 1.5 : 2.5;
            var star = new Ellipse { Width = size, Height = size, Fill = new SolidColorBrush(i % 9 == 0 ? Gold : Ink), Opacity = 0.15 + _random.NextDouble() * 0.45 };
            Canvas.SetLeft(star, _random.NextDouble() * Sky.ActualWidth);
            Canvas.SetTop(star, _random.NextDouble() * Sky.ActualHeight);
            Sky.Children.Add(star);
            if (_motion && i % 4 == 0)
            {
                star.BeginAnimation(OpacityProperty, new DoubleAnimation(0.1, 0.9, TimeSpan.FromSeconds(1.5 + _random.NextDouble() * 2.5))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    BeginTime = TimeSpan.FromSeconds(_random.NextDouble() * 3),
                });
            }
        }
    }

    /// <summary>The check pops in and gold and violet sparks fly out from it.</summary>
    private void Celebrate()
    {
        if (!_motion) return;
        UpdateLayout();
        DonePop.BeginAnimation(ScaleTransform.ScaleXProperty, Pop());
        DonePop.BeginAnimation(ScaleTransform.ScaleYProperty, Pop());

        var origin = Done.TranslatePoint(new Point(32, 32), Confetti);
        for (var i = 0; i < 46; i++)
        {
            var spark = new Ellipse { Width = 4 + _random.NextDouble() * 5, Height = 4 + _random.NextDouble() * 5, Fill = new SolidColorBrush(i % 3 == 0 ? Violet : Gold) };
            var move = new TranslateTransform(origin.X, origin.Y);
            spark.RenderTransform = move;
            Confetti.Children.Add(spark);
            var angle = _random.NextDouble() * Math.PI * 2;
            var distance = 90 + _random.NextDouble() * 220;
            var duration = TimeSpan.FromSeconds(0.9 + _random.NextDouble() * 0.8);
            var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
            move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(origin.X + Math.Cos(angle) * distance, duration) { EasingFunction = ease });
            move.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(origin.Y + Math.Sin(angle) * distance + 60, duration) { EasingFunction = ease });
            var fade = new DoubleAnimation(1, 0, duration);
            fade.Completed += (_, _) => Confetti.Children.Remove(spark);
            spark.BeginAnimation(OpacityProperty, fade);
        }
    }

    private static DoubleAnimationUsingKeyFrames Pop() => new()
    {
        KeyFrames =
        {
            new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)),
            new EasingDoubleKeyFrame(1.18, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(260)), new CubicEase { EasingMode = EasingMode.EaseOut }),
            new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(420))),
        },
    };
}
