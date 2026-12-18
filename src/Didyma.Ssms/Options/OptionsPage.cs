using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;

namespace Didyma.Ssms.Options;

/// <summary>
/// Tools › Options › Didyma: points to Didyma's own settings window, which saves each change as
/// it is made, so this page has nothing to keep and Cancel has nothing to undo.
/// </summary>
[Guid("5b0f2d47-3c1e-4f2a-9a8e-6d1c7e0b9f31")]
public sealed class OptionsPage : UIElementDialogPage
{
    private UIElement? _view;

    protected override UIElement Child => _view ??= Launcher();

    public override void LoadSettingsFromStorage()
    {
        // Kept by UserSettings.
    }

    public override void SaveSettingsToStorage()
    {
        // Saved by the settings window as each change is made.
    }

    private static UIElement Launcher()
    {
        var panel = new StackPanel { Margin = new Thickness(16, 14, 16, 16) };
        panel.SetResourceReference(TextBlock.ForegroundProperty, ThemedDialogColors.WindowPanelTextBrushKey);
        var title = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        var mark = Brand.Mark(36);
        mark.Margin = new Thickness(0, 0, 12, 0);
        title.Children.Add(mark);
        title.Children.Add(new TextBlock { Text = "Didyma", FontFamily = Brand.Display, FontSize = 22, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center });
        panel.Children.Add(title);
        panel.Children.Add(new TextBlock
        {
            Text = "Didyma's settings have a window of their own, with search, and every change is saved as you make it.",
            TextWrapping = TextWrapping.Wrap,
            FontFamily = Brand.Font,
            Margin = new Thickness(0, 0, 0, 14),
        });
        var open = new Button { Content = "Open Didyma Settings", Padding = new Thickness(16, 6, 16, 6), HorizontalAlignment = HorizontalAlignment.Left, FontFamily = Brand.Font };
        open.Click += (_, _) => SettingsWindow.ShowSingle();
        panel.Children.Add(open);
        return panel;
    }
}
