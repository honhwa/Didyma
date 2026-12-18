using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text.Editor;

namespace Didyma.Ssms.Editor;

/// <summary>A small box under the caret (over SSMS without a view) asking for a name: Enter accepts, Esc or clicking away cancels.</summary>
internal sealed class RenamePrompt : Window
{
    private readonly TextBox _box = new() { MinWidth = 220, Padding = new Thickness(4, 2, 4, 2), FontSize = 13 };
    private bool _closing;

    /// <summary>The name typed, trimmed; null when cancelled.</summary>
    public static string? Ask(IWpfTextView? view, string current, string title)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var prompt = new RenamePrompt(view, current, title);
        return prompt.ShowDialog() == true ? prompt._box.Text.Trim() : null;
    }

    private RenamePrompt(IWpfTextView? view, string current, string title)
    {
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        Brand.Apply(this);
        ShowInTaskbar = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        Title = PackageIds.DisplayName + " " + title;
        new WindowInteropHelper(this).Owner = System.Diagnostics.Process.GetCurrentProcess().MainWindowHandle;

        _box.Text = current;
        _box.FontFamily = new FontFamily("Consolas, Cascadia Mono, Courier New");
        _box.SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        _box.SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        var label = new TextBlock { Text = title + "   Enter ✓  Esc ✕", Margin = new Thickness(0, 0, 0, 4), Opacity = 0.8 };
        label.SetResourceReference(TextBlock.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        var panel = new StackPanel { Margin = new Thickness(8, 6, 8, 8) };
        panel.Children.Add(label);
        panel.Children.Add(_box);
        var frame = new Border { BorderThickness = new Thickness(1), BorderBrush = Brand.AccentBrush, Child = panel };
        frame.SetResourceReference(Border.BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        Content = frame;

        if (view is null) WindowStartupLocation = WindowStartupLocation.CenterOwner;
        else PlaceAtCaret(view);
        Loaded += (_, _) =>
        {
            _box.Focus();
            _box.SelectAll();
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key is Key.Enter or Key.Escape)
            {
                Finish(e.Key == Key.Enter);
                e.Handled = true;
            }
        };
        Closing += (_, _) => _closing = true;
        Deactivated += (_, _) => Finish(false);
    }

    private void Finish(bool accept)
    {
        if (_closing) return;
        _closing = true;
        DialogResult = accept;
    }

    private void PlaceAtCaret(IWpfTextView view)
    {
        try
        {
            var zoom = view.ZoomLevel / 100;
            var line = view.TextViewLines.GetTextViewLineContainingBufferPosition(view.Caret.Position.BufferPosition);
            var local = new Point((view.Caret.Left - view.ViewportLeft) * zoom, ((line?.Bottom ?? view.Caret.Bottom) - view.ViewportTop) * zoom + 4);
            var device = view.VisualElement.PointToScreen(local);
            var dip = PresentationSource.FromVisual(view.VisualElement)?.CompositionTarget?.TransformFromDevice.Transform(device) ?? device;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = Math.Max(SystemParameters.WorkArea.Left, Math.Min(dip.X, SystemParameters.WorkArea.Right - 260));
            Top = Math.Min(dip.Y, SystemParameters.WorkArea.Bottom - 80);
        }
        catch
        {
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
    }
}
