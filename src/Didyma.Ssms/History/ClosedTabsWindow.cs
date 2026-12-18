using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Didyma.Core.History;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;

namespace Didyma.Ssms.History;

/// <summary>The recently closed query windows, newest first; Enter or a double-click reopens one.</summary>
internal sealed class ClosedTabsWindow : DialogWindow
{
    private readonly ListBox _list = new() { BorderThickness = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Stretch };

    public static void ShowList()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var tabs = ClosedTabRecorder.Items;
        if (tabs.Count == 0)
        {
            Log.Info("There is no closed query window to reopen.");
            return;
        }

        var window = new ClosedTabsWindow();
        foreach (var tab in tabs) window._list.Items.Add(Row(tab));
        window._list.SelectedIndex = 0;
        if (window.ShowModal() == true && (window._list.SelectedItem as ListBoxItem)?.Tag is ClosedTab chosen)
        {
            ClosedTabRecorder.Reopen(chosen);
        }
    }

    private ClosedTabsWindow()
    {
        Title = "Recently Closed - Didyma";
        Brand.Apply(this);
        Width = 620;
        Height = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        HasHelpButton = false;
        ThemedDialogStyleLoader.SetUseDefaultThemedDialogStyles(this, true);
        SetResourceReference(BackgroundProperty, ThemedDialogColors.WindowPanelBrushKey);
        SetResourceReference(ForegroundProperty, ThemedDialogColors.WindowPanelTextBrushKey);
        _list.SetResourceReference(BackgroundProperty, ThemedDialogColors.WindowPanelBrushKey);
        _list.SetResourceReference(ForegroundProperty, ThemedDialogColors.WindowPanelTextBrushKey);

        var hint = new TextBlock { Text = "Enter or double-click reopens the window. Esc closes this list.", Opacity = 0.7, FontSize = 11, Margin = new Thickness(10, 6, 10, 8) };
        DockPanel.SetDock(hint, Dock.Bottom);
        var layout = new DockPanel();
        layout.Children.Add(hint);
        layout.Children.Add(_list);
        Content = layout;

        _list.MouseDoubleClick += (_, _) => DialogResult = _list.SelectedItem is not null;
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) DialogResult = _list.SelectedItem is not null;
            else if (e.Key == Key.Escape) DialogResult = false;
        };
        Loaded += (_, _) => (_list.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem)?.Focus();
    }

    private static ListBoxItem Row(ClosedTab tab)
    {
        var title = tab.FilePath.Length > 0
            ? Path.GetFileName(tab.FilePath)
            : tab.Text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
        if (title.Length > 90) title = title.Substring(0, 90) + "…";

        var closed = tab.ClosedUtc.ToLocalTime();
        var when = closed.Date == DateTime.Today ? closed.ToString("t", CultureInfo.CurrentCulture) : closed.ToString("g", CultureInfo.CurrentCulture);
        var where = tab.Server.Length == 0 ? "not connected" : tab.Database.Length == 0 ? tab.Server : $"{tab.Server} / {tab.Database}";

        var text = new StackPanel { Margin = new Thickness(6, 3, 6, 3) };
        text.Children.Add(new TextBlock { Text = title, TextTrimming = TextTrimming.CharacterEllipsis });
        text.Children.Add(new TextBlock { Text = $"{where} · closed {when}", Opacity = 0.7, FontSize = 11 });
        return new ListBoxItem { Content = text, Tag = tab };
    }
}
