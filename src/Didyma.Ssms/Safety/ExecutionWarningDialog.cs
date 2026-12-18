using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Didyma.Core.Safety;
using Microsoft.VisualStudio.PlatformUI;

namespace Didyma.Ssms.Safety;

/// <summary>
/// "Run these statements?" with the risky statements by line, and Run / Cancel. Cancel is the
/// default button, so Enter and Esc both keep the query from running.
/// </summary>
internal sealed class ExecutionWarningDialog : DialogWindow
{
    public static bool Confirm(IReadOnlyList<DangerousStatement> statements, (string Server, string Database, string Login)? window, ServerEnvironment? environment) =>
        new ExecutionWarningDialog(statements, window, environment).ShowModal() == true;

    private ExecutionWarningDialog(IReadOnlyList<DangerousStatement> statements, (string Server, string Database, string Login)? window, ServerEnvironment? environment)
    {
        Title = "Didyma";
        Width = 560;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        HasHelpButton = false;
        ThemedDialogStyleLoader.SetUseDefaultThemedDialogStyles(this, true);
        Brand.Apply(this);
        SetResourceReference(BackgroundProperty, ThemedDialogColors.WindowPanelBrushKey);
        SetResourceReference(ForegroundProperty, ThemedDialogColors.WindowPanelTextBrushKey);

        var layout = new StackPanel();
        if (environment is { } env)
        {
            layout.Children.Add(new Border
            {
                Background = EnvironmentStyle.Background(env),
                Padding = new Thickness(14, 6, 14, 6),
                Child = new TextBlock
                {
                    Text = env.ToString().ToUpperInvariant() + (window is { } w ? $"   {w.Server} / {w.Database}" : ""),
                    Foreground = EnvironmentStyle.Foreground(env),
                    FontWeight = FontWeights.SemiBold,
                },
            });
        }

        var body = new StackPanel { Margin = new Thickness(16, 12, 16, 8) };
        body.Children.Add(new TextBlock { Text = "Run these statements?", FontSize = 15, FontWeight = FontWeights.SemiBold });
        var where = environment is null && window is { } target ? $" on {target.Server} / {target.Database}" : "";
        body.Children.Add(new TextBlock
        {
            Text = $"They touch every row of a table, or remove an object{where}:",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 8),
        });

        var list = new StackPanel();
        foreach (var statement in statements)
        {
            var row = new DockPanel { Margin = new Thickness(0, 1, 0, 1) };
            var line = new TextBlock { Text = $"Line {statement.Line}", Width = 70, Opacity = 0.7 };
            DockPanel.SetDock(line, Dock.Left);
            row.Children.Add(line);
            row.Children.Add(new TextBlock { Text = statement.Description, FontFamily = new FontFamily("Consolas, Cascadia Mono, Courier New"), TextTrimming = TextTrimming.CharacterEllipsis });
            list.Children.Add(row);
        }

        body.Children.Add(new ScrollViewer { Content = list, MaxHeight = 260, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        body.Children.Add(new TextBlock
        {
            Text = "Add -- nowarn to a statement's first line to stop asking for it.",
            FontSize = 11,
            Opacity = 0.7,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 10, 0, 0),
        });
        layout.Children.Add(body);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(16, 4, 16, 14) };
        var run = new Button { Content = "_Run", MinWidth = 86, Margin = new Thickness(0, 0, 8, 0) };
        run.Click += (_, _) => DialogResult = true;
        var cancel = new Button { Content = "Cancel", MinWidth = 86, IsDefault = true, IsCancel = true };
        buttons.Children.Add(run);
        buttons.Children.Add(cancel);
        layout.Children.Add(buttons);

        Content = layout;
        Loaded += (_, _) => cancel.Focus();
    }
}
