using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;
using Microsoft.VisualStudio.PlatformUI;

namespace Didyma.Ssms;

/// <summary>What Didyma's list windows (Query History, SQL Search) are built from: a search box, flat tool buttons and a grid in the SSMS theme's colours.</summary>
internal static class WindowParts
{
    /// <summary><paramref name="box"/> in the theme's colours, with a placeholder and a clear cross inside it.</summary>
    public static Grid SearchBox(TextBox box, string placeholder)
    {
        var hint = new TextBlock { Text = placeholder, Opacity = 0.55, Margin = new Thickness(7, 0, 24, 0), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false, TextTrimming = TextTrimming.CharacterEllipsis };
        var clear = new Button { Content = "\u2715", Width = 20, Padding = new Thickness(0), BorderThickness = new Thickness(0), Background = Brushes.Transparent, HorizontalAlignment = HorizontalAlignment.Right, Cursor = Cursors.Hand, ToolTip = "Clear the search" };
        clear.SetResourceReference(Control.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        clear.Visibility = Visibility.Collapsed;
        clear.Click += (_, _) =>
        {
            box.Text = "";
            box.Focus();
        };
        box.TextChanged += (_, _) =>
        {
            hint.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            clear.Visibility = box.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        };
        box.SetResourceReference(Control.BackgroundProperty, EnvironmentColors.ComboBoxBackgroundBrushKey);
        box.SetResourceReference(Control.ForegroundProperty, EnvironmentColors.ComboBoxTextBrushKey);
        box.SetResourceReference(Control.BorderBrushProperty, EnvironmentColors.ComboBoxBorderBrushKey);
        box.SetResourceReference(TextBoxBase.CaretBrushProperty, EnvironmentColors.ComboBoxTextBrushKey);

        var grid = new Grid();
        grid.Children.Add(box);
        grid.Children.Add(hint);
        grid.Children.Add(clear);
        return grid;
    }

    /// <summary>A flat button of an icon, <paramref name="text"/> or both.</summary>
    public static Button ToolButton(ImageMoniker icon, TextBlock? text, string tip)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        content.Children.Add(new CrispImage { Moniker = icon, Width = 16, Height = 16, Margin = new Thickness(0, 0, text is null ? 0 : 5, 0) });
        if (text is not null) content.Children.Add(text);
        var button = new Button { Content = content, Padding = new Thickness(5, 2, 5, 2), BorderThickness = new Thickness(0), Background = Brushes.Transparent, Cursor = Cursors.Hand, ToolTip = tip };
        AutomationProperties.SetName(button, tip);
        button.SetResourceReference(Control.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        return button;
    }

    /// <summary>An empty menu in the theme's colours (the stock one is always light), under <paramref name="anchor"/> when there is one.</summary>
    public static ContextMenu Menu(FrameworkElement? anchor = null)
    {
        var menu = new ContextMenu { MaxHeight = 520, Style = Brand.MenuStyle };
        Brand.Apply(menu);
        if (anchor is null) return menu;
        menu.PlacementTarget = anchor;
        menu.Placement = PlacementMode.Bottom;
        return menu;
    }

    /// <summary>A read-only grid of whole rows with virtualized rows and columns, whose headers, cells and selection follow the theme (the stock grid draws them light).</summary>
    public static void Style(DataGrid grid)
    {
        grid.AutoGenerateColumns = false;
        grid.IsReadOnly = true;
        grid.SelectionUnit = DataGridSelectionUnit.FullRow;
        grid.HeadersVisibility = DataGridHeadersVisibility.Column;
        grid.GridLinesVisibility = DataGridGridLinesVisibility.None;
        grid.RowHeight = 22;
        grid.CanUserResizeRows = false;
        grid.BorderThickness = new Thickness(0, 1, 0, 1);
        grid.EnableRowVirtualization = true;
        grid.EnableColumnVirtualization = true;
        VirtualizingPanel.SetVirtualizationMode(grid, VirtualizationMode.Recycling);
        grid.SetResourceReference(Control.BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        grid.SetResourceReference(DataGrid.RowBackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        grid.SetResourceReference(Control.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        grid.SetResourceReference(Control.BorderBrushProperty, EnvironmentColors.ToolWindowBorderBrushKey);

        var header = new Style(typeof(DataGridColumnHeader));
        header.Setters.Add(new Setter(Control.BackgroundProperty, new DynamicResourceExtension(HeaderColors.DefaultBrushKey)));
        header.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension(HeaderColors.DefaultTextBrushKey)));
        header.Setters.Add(new Setter(Control.BorderBrushProperty, new DynamicResourceExtension(HeaderColors.SeparatorLineBrushKey)));
        header.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0, 0, 1, 1)));
        header.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(5, 3, 5, 3)));
        header.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        grid.ColumnHeaderStyle = header;

        var cell = new Style(typeof(DataGridCell));
        cell.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0)));
        cell.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(4, 0, 4, 0)));
        cell.Setters.Add(new Setter(FrameworkElement.FocusVisualStyleProperty, null));
        var selected = new Trigger { Property = DataGridCell.IsSelectedProperty, Value = true };
        selected.Setters.Add(new Setter(Control.BackgroundProperty, new DynamicResourceExtension(TreeViewColors.SelectedItemActiveBrushKey)));
        selected.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension(TreeViewColors.SelectedItemActiveTextBrushKey)));
        selected.Setters.Add(new Setter(Control.BorderBrushProperty, new DynamicResourceExtension(TreeViewColors.SelectedItemActiveBrushKey)));
        cell.Triggers.Add(selected);
        grid.CellStyle = cell;
    }

    public static DataGridTextColumn TextColumn(string header, string path, DataGridLength width, double minWidth, bool alignRight = false)
    {
        var column = new DataGridTextColumn { Header = header, Binding = new Binding(path), Width = width, MinWidth = minWidth };
        var style = new Style(typeof(TextBlock));
        style.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
        style.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center));
        if (alignRight)
        {
            style.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Right));
            style.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(0, 0, 10, 0)));
            column.Header = new TextBlock { Text = header, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 5, 0) };
        }
        column.ElementStyle = style;
        return column;
    }
}
