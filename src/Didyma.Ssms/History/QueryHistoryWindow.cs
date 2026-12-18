using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using EnvDTE;
using Microsoft.SqlServer.Management.UI.VSIntegration;
using Microsoft.SqlServer.Management.UI.VSIntegration.Editors;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Didyma.Core.History;

namespace Didyma.Ssms.History;

[Guid("1994d80f-6ace-469f-96fa-dbf7c90b32e0")]
public sealed class QueryHistoryWindow : ToolWindowPane
{
    public QueryHistoryWindow() : base(null)
    {
        Caption = "Query History";
        Content = new QueryHistoryControl();
    }
}

/// <summary>One row of the history grid.</summary>
internal sealed class HistoryRow
{
    /// <param name="outlier">Why the run's cost is far above the earlier runs of the same query (see CostOutliers); null when it is not.</param>
    public HistoryRow(HistoryEntry entry, string? outlier = null)
    {
        Entry = entry;
        QueryText = Flatten(entry.Text);
        ExecutedOn = entry.StartedUtc.ToLocalTime();
        Outlier = outlier;
    }

    public string? Outlier { get; }
    public bool IsOutlier => Outlier is not null;
    public long CpuMs => Entry.CpuMs ?? -1;
    public long LogicalReads => Entry.LogicalReads ?? -1;

    // The note starts with "CPU" and names "reads" for the measures that are far above.
    public string Cpu => Entry.CpuMs is { } cpu ? (Outlier?.StartsWith("CPU", StringComparison.Ordinal) == true ? "\u25B2 " : "") + cpu.ToString("N0", CultureInfo.CurrentCulture) : "";
    public string Reads => Entry.LogicalReads is { } reads ? (Outlier?.Contains("reads") == true ? "\u25B2 " : "") + reads.ToString("N0", CultureInfo.CurrentCulture) : "";

    public HistoryEntry Entry { get; }
    public string QueryText { get; }
    public int Size => Entry.Size;
    public DateTime ExecutedOn { get; }
    public DateTime Day => ExecutedOn.Date;
    public long DurationMs => Entry.DurationMs ?? -1;
    public string Duration => QueryHistory.FormatDuration(Entry.DurationMs);
    public string Source => Entry.Source;
    public string Server => Entry.Server;
    public string User => Entry.Login;
    public string Database => Entry.Database;

    public ImageMoniker Status => Entry.Status switch
    {
        RunStatus.Succeeded => KnownMonikers.StatusOK,
        RunStatus.Failed => KnownMonikers.StatusError,
        RunStatus.Cancelled => KnownMonikers.StatusNo,
        _ => KnownMonikers.StatusStopped,
    };

    public string StatusText => Entry.Status == RunStatus.Unknown ? "Result not seen" : Entry.Status.ToString();

    /// <summary>The query on one line, as the grid shows it.</summary>
    private static string Flatten(string text)
    {
        var sb = new StringBuilder(Math.Min(text.Length, 400));
        var space = false;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                space = sb.Length > 0;
                continue;
            }

            if (space) sb.Append(' ');
            space = false;
            sb.Append(c);
            if (sb.Length >= 400) break;
        }

        return sb.ToString();
    }
}

/// <summary>
/// Whether a history group is open, by its name, for the group headers' fold toggles: kept here so
/// a group stays folded when the grid is refilled after the next run. Public for the XAML that uses it.
/// </summary>
public sealed class HistoryGroupFolds : IValueConverter
{
    public static readonly HistoryGroupFolds Instance = new();

    internal readonly HashSet<string> Folded = new(StringComparer.Ordinal);

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => !(value is string name && Folded.Contains(name));

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>A group's name as its header shows it: Today, Yesterday or the date for days, (Blanks) for an empty value.</summary>
internal sealed class HistoryGroupName : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        DateTime day when day == DateTime.Today => "Today",
        DateTime day when day == DateTime.Today.AddDays(-1) => "Yesterday",
        DateTime day => day.ToString("D", CultureInfo.CurrentCulture),
        string { Length: 0 } or null => "(Blanks)",
        _ => value.ToString(),
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>
/// The query history: a toolbar with search, period, grouping, CSV export and clear; a grid of runs with
/// their result, size, time, duration, CPU, reads, source, server, user and database; and the selected
/// query in full, coloured, with line numbers. Double-click opens a query in a new window.
/// </summary>
internal sealed class QueryHistoryControl : UserControl
{
    private const int MaxShown = 20_000;

    private static readonly (string Label, Func<DateTime, DateTime?> Since)[] Periods =
    {
        ("Today", now => now.Date),
        ("7 Days", now => now.AddDays(-7)),
        ("30 Days", now => now.AddDays(-30)),
        ("90 Days", now => now.AddDays(-90)),
        ("All", _ => null),
    };

    // Group by: the row property and its order, ahead of the column the grid is sorted on.
    private static readonly (string Label, string? Property, ListSortDirection Order)[] Groups =
    {
        ("None", null, ListSortDirection.Ascending),
        ("Day", nameof(HistoryRow.Day), ListSortDirection.Descending),
        ("Status", nameof(HistoryRow.StatusText), ListSortDirection.Ascending),
        ("Source", nameof(HistoryRow.Source), ListSortDirection.Ascending),
        ("Server", nameof(HistoryRow.Server), ListSortDirection.Ascending),
        ("User", nameof(HistoryRow.User), ListSortDirection.Ascending),
        ("Database", nameof(HistoryRow.Database), ListSortDirection.Ascending),
    };

    // A header per group with a fold toggle, the name and the count; the rows below fold with it.
    private const string GroupXaml = @"
<GroupStyle xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
            xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'
            xmlns:h='clr-namespace:Didyma.Ssms.History;assembly=Didyma.Ssms'>
  <GroupStyle.ContainerStyle>
    <Style TargetType='GroupItem'>
      <Setter Property='Template'>
        <Setter.Value>
          <ControlTemplate TargetType='GroupItem'>
            <ControlTemplate.Resources>
              <BooleanToVisibilityConverter x:Key='Shown' />
            </ControlTemplate.Resources>
            <DockPanel>
              <ToggleButton x:Name='Fold' DockPanel.Dock='Top' Focusable='False' Cursor='Hand'
                            Foreground='{Binding Foreground, RelativeSource={RelativeSource AncestorType=DataGrid}}'
                            IsChecked='{Binding Name, Mode=OneWay, Converter={x:Static h:HistoryGroupFolds.Instance}}'>
                <ToggleButton.Template>
                  <ControlTemplate TargetType='ToggleButton'>
                    <Grid Background='Transparent'>
                      <Border Background='{TemplateBinding Foreground}' Opacity='0.07' />
                      <Border Background='{TemplateBinding Foreground}' Opacity='0.18' Height='1' VerticalAlignment='Bottom' />
                      <StackPanel Orientation='Horizontal' Margin='6,4,6,4'>
                        <Path x:Name='Chevron' Data='M 0 0 L 4 4 L 0 8 Z' Fill='{TemplateBinding Foreground}' VerticalAlignment='Center' Margin='3,0,10,0' RenderTransformOrigin='0.5,0.5' />
                        <ContentPresenter VerticalAlignment='Center' />
                      </StackPanel>
                    </Grid>
                    <ControlTemplate.Triggers>
                      <Trigger Property='IsChecked' Value='True'>
                        <Setter TargetName='Chevron' Property='RenderTransform'>
                          <Setter.Value><RotateTransform Angle='90' /></Setter.Value>
                        </Setter>
                      </Trigger>
                    </ControlTemplate.Triggers>
                  </ControlTemplate>
                </ToggleButton.Template>
                <StackPanel Orientation='Horizontal'>
                  <TextBlock Text='{Binding Name}' FontWeight='SemiBold' />
                  <TextBlock Text='{Binding ItemCount, StringFormat={}{0:N0}}' Opacity='0.6' Margin='10,0,0,0' />
                </StackPanel>
              </ToggleButton>
              <ItemsPresenter Visibility='{Binding IsChecked, ElementName=Fold, Converter={StaticResource Shown}}' />
            </DockPanel>
          </ControlTemplate>
        </Setter.Value>
      </Setter>
    </Style>
  </GroupStyle.ContainerStyle>
</GroupStyle>";

    private readonly TextBox _search = new() { Width = 220, Padding = new Thickness(4, 2, 22, 2), VerticalContentAlignment = VerticalAlignment.Center };
    private readonly TextBlock _periodText = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _groupText = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _count = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 8, 0) };
    private readonly DataGrid _grid = new();
    private readonly SqlPreview _preview = new();
    private readonly DispatcherTimer _searchDelay = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private int _period = 1;
    private int _group;
    private List<HistoryRow> _rows = new();
    // Per column, the values left ticked in its filter; a column without an entry shows every value.
    private readonly Dictionary<string, HashSet<string>> _filters = new();
    private readonly Dictionary<string, CrispImage> _filterIcons = new();

    public QueryHistoryControl()
    {
        FontFamily = Brand.Font;
        Brand.Apply(this);
        SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(3, GridUnitType.Star), MinHeight = 80 });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(2, GridUnitType.Star), MinHeight = 60 });

        root.Children.Add(Toolbar());

        BuildGrid();
        Grid.SetRow(_grid, 1);
        root.Children.Add(_grid);

        var splitter = new GridSplitter { Height = 5, HorizontalAlignment = HorizontalAlignment.Stretch, ResizeDirection = GridResizeDirection.Rows };
        splitter.SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBorderBrushKey);
        Grid.SetRow(splitter, 2);
        root.Children.Add(splitter);

        Grid.SetRow(_preview, 3);
        root.Children.Add(_preview);
        Content = root;

        _search.TextChanged += (_, _) => { _searchDelay.Stop(); _searchDelay.Start(); };
        _searchDelay.Tick += (_, _) => { _searchDelay.Stop(); Refresh(); };
        IsVisibleChanged += (_, _) => { if (IsVisible) Refresh(); };
        HistoryRecorder.History.Changed += (_, _) => _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (IsVisible) Refresh();
        });
    }

    private HistoryEntry? Selected => (_grid.SelectedItem as HistoryRow)?.Entry;

    private UIElement Toolbar()
    {
        var bar = new DockPanel { Margin = new Thickness(6, 5, 6, 5), LastChildFill = false };

        // Search, with its placeholder and a clear cross inside the box.
        var placeholder = new TextBlock { Text = "Search", Opacity = 0.55, Margin = new Thickness(7, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        var clear = new Button { Content = "\u2715", Width = 20, Padding = new Thickness(0), BorderThickness = new Thickness(0), Background = System.Windows.Media.Brushes.Transparent, HorizontalAlignment = HorizontalAlignment.Right, Cursor = Cursors.Hand, ToolTip = "Clear the search" };
        clear.SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        clear.Click += (_, _) => _search.Text = "";
        _search.TextChanged += (_, _) => placeholder.Visibility = _search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _search.SetResourceReference(BackgroundProperty, EnvironmentColors.ComboBoxBackgroundBrushKey);
        _search.SetResourceReference(ForegroundProperty, EnvironmentColors.ComboBoxTextBrushKey);
        _search.SetResourceReference(BorderBrushProperty, EnvironmentColors.ComboBoxBorderBrushKey);
        _search.SetResourceReference(TextBoxBase.CaretBrushProperty, EnvironmentColors.ComboBoxTextBrushKey);

        var searchBox = new Grid();
        searchBox.Children.Add(_search);
        searchBox.Children.Add(placeholder);
        searchBox.Children.Add(clear);
        DockPanel.SetDock(searchBox, Dock.Left);
        bar.Children.Add(searchBox);

        var period = ToolButton(KnownMonikers.Calendar, _periodText, "Show the runs of this period");
        period.Margin = new Thickness(14, 0, 0, 0);
        period.Click += (_, _) => ShowPeriods(period);
        DockPanel.SetDock(period, Dock.Left);
        bar.Children.Add(period);

        var group = ToolButton(KnownMonikers.GroupBy, _groupText, "Group the runs by a column");
        group.Margin = new Thickness(10, 0, 0, 0);
        group.Click += (_, _) => ShowGroups(group);
        DockPanel.SetDock(group, Dock.Left);
        bar.Children.Add(group);

        var export = ToolButton(KnownMonikers.ExportData, new TextBlock { Text = "Export to CSV...", VerticalAlignment = VerticalAlignment.Center }, "Save the runs shown as a CSV file");
        export.Margin = new Thickness(10, 0, 0, 0);
        export.Click += (_, _) => ExportCsv();
        DockPanel.SetDock(export, Dock.Left);
        bar.Children.Add(export);

        var clearAll = ToolButton(KnownMonikers.ClearWindowContent, new TextBlock { Text = "Clear", VerticalAlignment = VerticalAlignment.Center }, "Delete the whole query history");
        clearAll.Margin = new Thickness(10, 0, 0, 0);
        clearAll.Click += (_, _) => ClearAll();
        DockPanel.SetDock(clearAll, Dock.Left);
        bar.Children.Add(clearAll);

        var more = ToolButton(KnownMonikers.Ellipsis, null, "More");
        more.Click += (_, _) =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var menu = RowMenu();
            menu.PlacementTarget = more;
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
        };
        DockPanel.SetDock(more, Dock.Right);
        bar.Children.Add(more);
        DockPanel.SetDock(_count, Dock.Right);
        bar.Children.Add(_count);
        UpdatePeriodText();
        _groupText.Text = $"Group by: {Groups[_group].Label}  \u25BE";
        return bar;
    }

    private static Button ToolButton(ImageMoniker icon, TextBlock? text, string tip)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        content.Children.Add(new CrispImage { Moniker = icon, Width = 16, Height = 16, Margin = new Thickness(0, 0, text is null ? 0 : 5, 0) });
        if (text is not null) content.Children.Add(text);
        var button = new Button { Content = content, Padding = new Thickness(5, 2, 5, 2), BorderThickness = new Thickness(0), Background = System.Windows.Media.Brushes.Transparent, Cursor = Cursors.Hand, ToolTip = tip };
        button.SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        return button;
    }

    private void ShowPeriods(FrameworkElement anchor)
    {
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
        for (var i = 0; i < Periods.Length; i++)
        {
            var index = i;
            var item = new MenuItem { Header = Periods[i].Label, IsCheckable = true, IsChecked = i == _period };
            item.Click += (_, _) =>
            {
                _period = index;
                Refresh();
            };
            menu.Items.Add(item);
        }

        menu.IsOpen = true;
    }

    private void ShowGroups(FrameworkElement anchor)
    {
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
        for (var i = 0; i < Groups.Length; i++)
        {
            var index = i;
            var item = new MenuItem { Header = Groups[i].Label, IsCheckable = true, IsChecked = i == _group };
            item.Click += (_, _) =>
            {
                _group = index;
                _groupText.Text = $"Group by: {Groups[_group].Label}  \u25BE";
                HistoryGroupFolds.Instance.Folded.Clear();
                if (_grid.ItemsSource is ICollectionView view) Arrange(view);
            };
            menu.Items.Add(item);
        }

        menu.IsOpen = true;
    }

    /// <summary>The grouping, then the sorted column, on the grid's view.</summary>
    private void Arrange(ICollectionView view)
    {
        // Read first: clearing the view's sort clears the columns' sort arrows too.
        var sorted = _grid.Columns.FirstOrDefault(c => c.SortDirection is not null);
        var direction = sorted?.SortDirection;
        var property = Groups[_group].Property;
        using (view.DeferRefresh())
        {
            view.GroupDescriptions.Clear();
            view.SortDescriptions.Clear();
            // The sorts go in before the grouping, so the grid adds no ascending sort of its own for the group.
            if (property is not null) view.SortDescriptions.Add(new SortDescription(property, Groups[_group].Order));
            if (sorted is not null) view.SortDescriptions.Add(new SortDescription(sorted.SortMemberPath, direction!.Value));
            if (property is not null) view.GroupDescriptions.Add(new PropertyGroupDescription(property, new HistoryGroupName()));
        }

        if (sorted is not null) sorted.SortDirection = direction;
    }

    private void UpdatePeriodText()
    {
        var now = DateTime.Now;
        _periodText.Text = Periods[_period].Since(now) is { } start
            ? $"Period: {Periods[_period].Label} ({start.ToString("g", CultureInfo.CurrentCulture)} - {now.ToString("g", CultureInfo.CurrentCulture)})  \u25BE"
            : "Period: All  \u25BE";
    }

    private void BuildGrid()
    {
        _grid.AutoGenerateColumns = false;
        _grid.IsReadOnly = true;
        _grid.SelectionMode = DataGridSelectionMode.Single;
        _grid.SelectionUnit = DataGridSelectionUnit.FullRow;
        _grid.HeadersVisibility = DataGridHeadersVisibility.Column;
        _grid.GridLinesVisibility = DataGridGridLinesVisibility.None;
        _grid.RowHeight = 22;
        _grid.CanUserResizeRows = false;
        _grid.BorderThickness = new Thickness(0, 1, 0, 1);
        _grid.EnableRowVirtualization = true;
        _grid.EnableColumnVirtualization = true;
        VirtualizingPanel.SetVirtualizationMode(_grid, VirtualizationMode.Recycling);
        VirtualizingPanel.SetIsVirtualizingWhenGrouping(_grid, true);
        _grid.GroupStyle.Add((GroupStyle)System.Windows.Markup.XamlReader.Parse(GroupXaml));
        // Folding a group is remembered by its name, so it stays folded when the grid is refilled.
        RoutedEventHandler fold = (_, e) =>
        {
            if (e.OriginalSource is ToggleButton { Name: "Fold", DataContext: CollectionViewGroup { Name: string name } } toggle)
            {
                if (toggle.IsChecked == true) HistoryGroupFolds.Instance.Folded.Remove(name);
                else HistoryGroupFolds.Instance.Folded.Add(name);
            }
        };
        _grid.AddHandler(ToggleButton.CheckedEvent, fold);
        _grid.AddHandler(ToggleButton.UncheckedEvent, fold);
        // While grouped, a click on a column header sorts inside the groups, which keep their order.
        _grid.Sorting += (_, e) =>
        {
            if (Groups[_group].Property is null || _grid.ItemsSource is not ICollectionView view) return;
            e.Handled = true;
            var direction = e.Column.SortDirection == ListSortDirection.Ascending ? ListSortDirection.Descending : ListSortDirection.Ascending;
            foreach (var column in _grid.Columns) column.SortDirection = null;
            e.Column.SortDirection = direction;
            Arrange(view);
        };
        _grid.SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        _grid.SetResourceReference(DataGrid.RowBackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        _grid.SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        _grid.SetResourceReference(BorderBrushProperty, EnvironmentColors.ToolWindowBorderBrushKey);

        // Theme colours for the headers, the selected row and the cells, which the stock DataGrid draws in light colours.
        var header = new Style(typeof(DataGridColumnHeader));
        header.Setters.Add(new Setter(BackgroundProperty, new DynamicResourceExtension(HeaderColors.DefaultBrushKey)));
        header.Setters.Add(new Setter(ForegroundProperty, new DynamicResourceExtension(HeaderColors.DefaultTextBrushKey)));
        header.Setters.Add(new Setter(BorderBrushProperty, new DynamicResourceExtension(HeaderColors.SeparatorLineBrushKey)));
        header.Setters.Add(new Setter(BorderThicknessProperty, new Thickness(0, 0, 1, 1)));
        header.Setters.Add(new Setter(PaddingProperty, new Thickness(5, 3, 5, 3)));
        header.Setters.Add(new Setter(HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        _grid.ColumnHeaderStyle = header;

        var cell = new Style(typeof(DataGridCell));
        cell.Setters.Add(new Setter(BorderThicknessProperty, new Thickness(0)));
        cell.Setters.Add(new Setter(PaddingProperty, new Thickness(4, 0, 4, 0)));
        cell.Setters.Add(new Setter(FocusVisualStyleProperty, null));
        var selected = new Trigger { Property = DataGridCell.IsSelectedProperty, Value = true };
        selected.Setters.Add(new Setter(BackgroundProperty, new DynamicResourceExtension(TreeViewColors.SelectedItemActiveBrushKey)));
        selected.Setters.Add(new Setter(ForegroundProperty, new DynamicResourceExtension(TreeViewColors.SelectedItemActiveTextBrushKey)));
        selected.Setters.Add(new Setter(BorderBrushProperty, new DynamicResourceExtension(TreeViewColors.SelectedItemActiveBrushKey)));
        cell.Triggers.Add(selected);
        _grid.CellStyle = cell;

        var status = new FrameworkElementFactory(typeof(CrispImage));
        status.SetValue(WidthProperty, 16.0);
        status.SetValue(HeightProperty, 16.0);
        status.SetBinding(CrispImage.MonikerProperty, new Binding(nameof(HistoryRow.Status)));
        status.SetBinding(ToolTipProperty, new Binding(nameof(HistoryRow.StatusText)));
        _grid.Columns.Add(new DataGridTemplateColumn { Header = FilterHeader("", nameof(HistoryRow.StatusText)), Width = 40, CanUserSort = true, SortMemberPath = "Entry.Status", CellTemplate = new DataTemplate { VisualTree = status } });
        _grid.Columns.Add(Text("Query Text", nameof(HistoryRow.QueryText), new DataGridLength(4, DataGridLengthUnitType.Star), 200));
        _grid.Columns.Add(Text("Size (Bytes)", nameof(HistoryRow.Size), new DataGridLength(90), 60, alignRight: true));
        var executed = Text("Executed On", nameof(HistoryRow.ExecutedOn), new DataGridLength(140), 100);
        ((Binding)executed.Binding).StringFormat = "G";
        ((Binding)executed.Binding).ConverterCulture = CultureInfo.CurrentCulture;
        executed.SortDirection = ListSortDirection.Descending;
        _grid.Columns.Add(executed);
        var duration = Text("Duration", nameof(HistoryRow.Duration), new DataGridLength(95), 70);
        duration.SortMemberPath = nameof(HistoryRow.DurationMs);
        _grid.Columns.Add(duration);
        // Query Insights' measures; a run far above the earlier runs of the same query is bold, with why in its tooltip.
        foreach (var (title, text, sort) in new[] { ("CPU (ms)", nameof(HistoryRow.Cpu), nameof(HistoryRow.CpuMs)), ("Reads", nameof(HistoryRow.Reads), nameof(HistoryRow.LogicalReads)) })
        {
            var cost = Text(title, text, new DataGridLength(85), 60, alignRight: true);
            cost.SortMemberPath = sort;
            var outlier = new DataTrigger { Binding = new Binding(nameof(HistoryRow.IsOutlier)), Value = true };
            outlier.Setters.Add(new Setter(TextBlock.FontWeightProperty, FontWeights.Bold));
            outlier.Setters.Add(new Setter(ToolTipProperty, new Binding(nameof(HistoryRow.Outlier))));
            cost.ElementStyle.Triggers.Add(outlier);
            _grid.Columns.Add(cost);
        }
        foreach (var name in new[] { nameof(HistoryRow.Source), nameof(HistoryRow.Server), nameof(HistoryRow.User), nameof(HistoryRow.Database) })
        {
            var column = Text(name, name, new DataGridLength(1, DataGridLengthUnitType.Star), 80);
            column.Header = FilterHeader(name, name);
            _grid.Columns.Add(column);
        }

        _grid.SelectionChanged += (_, _) => _preview.Show(Selected?.Text ?? "");
        _grid.MouseDoubleClick += (_, e) =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(_grid, source) is DataGridRow) OpenSelected();
        };
        _grid.PreviewKeyDown += (_, e) =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (e.Key == Key.Enter)
            {
                OpenSelected();
                e.Handled = true;
            }
            else if (e.Key == Key.C && (Keyboard.Modifiers & ModifierKeys.Control) != 0 && Selected is { } entry)
            {
                Clipboard.SetText(entry.Text);
                e.Handled = true;
            }
        };
        _grid.ContextMenuOpening += (_, _) =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            _grid.ContextMenu = RowMenu();
        };
        _grid.ContextMenu = RowMenu();
    }

    private static DataGridTextColumn Text(string header, string path, DataGridLength width, double minWidth, bool alignRight = false)
    {
        var column = new DataGridTextColumn { Header = header, Binding = new Binding(path), Width = width, MinWidth = minWidth };
        var style = new Style(typeof(TextBlock));
        style.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
        style.Setters.Add(new Setter(VerticalAlignmentProperty, VerticalAlignment.Center));
        if (alignRight)
        {
            style.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Right));
            style.Setters.Add(new Setter(MarginProperty, new Thickness(0, 0, 10, 0)));
        }
        column.ElementStyle = style;
        return column;
    }

    /// <summary>A column title with a funnel that lists the column's values to tick, as a spreadsheet filter does.</summary>
    private FrameworkElement FilterHeader(string title, string property)
    {
        var icon = new CrispImage { Moniker = KnownMonikers.Filter, Width = 12, Height = 12, Opacity = 0.45 };
        _filterIcons[property] = icon;
        // A button of its own: the click filters and never reaches the header, so it does not sort.
        var button = new Button
        {
            Content = icon, Padding = new Thickness(2, 0, 2, 0), Margin = new Thickness(4, 0, 0, 0),
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), Focusable = false, Cursor = Cursors.Hand,
            ToolTip = "Filter by " + (title.Length == 0 ? "status" : title.ToLowerInvariant()),
        };
        button.Click += (_, e) =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            ShowFilter(button, property);
            e.Handled = true;
        };
        var panel = new DockPanel();
        DockPanel.SetDock(button, Dock.Right);
        panel.Children.Add(button);
        panel.Children.Add(new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        return panel;
    }

    private static Func<HistoryRow, string> ValueOf(string property) => property switch
    {
        nameof(HistoryRow.StatusText) => r => r.StatusText,
        nameof(HistoryRow.Source) => r => r.Source,
        nameof(HistoryRow.Server) => r => r.Server,
        nameof(HistoryRow.User) => r => r.User,
        _ => r => r.Database,
    };

    private void ShowFilter(FrameworkElement anchor, string property)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var value = ValueOf(property);
        _filters.TryGetValue(property, out var ticked);
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
        var all = new MenuItem { Header = new TextBlock { Text = "(Select All)" }, IsCheckable = true, StaysOpenOnClick = true };
        var items = _rows.GroupBy(value).OrderBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase)
            .Select(g => new MenuItem
            {
                // A TextBlock, so an underscore in a file name is shown rather than taken as an access key.
                Header = new TextBlock { Text = $"{(g.Key.Length == 0 ? "(Blanks)" : g.Key)}   {g.Count():N0}" },
                Tag = g.Key, IsCheckable = true, IsChecked = ticked?.Contains(g.Key) ?? true, StaysOpenOnClick = true,
            })
            .ToList();
        all.IsChecked = items.All(i => i.IsChecked);

        void Apply()
        {
            var picked = items.Where(i => i.IsChecked).Select(i => (string)i.Tag).ToList();
            if (picked.Count == items.Count) _filters.Remove(property);
            else _filters[property] = new HashSet<string>(picked, StringComparer.Ordinal);
            all.IsChecked = picked.Count == items.Count;
            ApplyFilters();
        }

        all.Click += (_, _) =>
        {
            foreach (var item in items) item.IsChecked = all.IsChecked;
            Apply();
        };
        menu.Items.Add(all);
        menu.Items.Add(new Separator());
        foreach (var item in items)
        {
            item.Click += (_, _) => Apply();
            menu.Items.Add(item);
        }

        menu.IsOpen = true;
    }

    /// <summary>The column filters on top of the search and the period, and the count of what is left.</summary>
    private void ApplyFilters()
    {
        if (_grid.ItemsSource is not ICollectionView view) return;
        var filters = _filters.Select(f => (Value: ValueOf(f.Key), Ticked: f.Value)).ToList();
        view.Filter = filters.Count == 0 ? null : o => filters.All(f => f.Ticked.Contains(f.Value((HistoryRow)o)));
        foreach (var icon in _filterIcons) icon.Value.Opacity = _filters.ContainsKey(icon.Key) ? 1 : 0.45;
        var shown = filters.Count == 0 ? _rows.Count : view.Cast<object>().Count();
        _count.Text = _rows.Count >= MaxShown && filters.Count == 0
            ? $"{MaxShown:N0}+ queries found"
            : $"{shown:N0} {(shown == 1 ? "query" : "queries")} found";
    }

    private ContextMenu RowMenu()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var menu = new ContextMenu();
        void Add(string text, Action action, bool needsRow = true)
        {
            var item = new MenuItem { Header = text, IsEnabled = !needsRow || Selected is not null };
            item.Click += (_, _) =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                action();
            };
            menu.Items.Add(item);
        }

        Add("Open in New Query Window", OpenSelected);
        Add("Insert at Caret", InsertSelected);
        Add("Copy Query", () => { if (Selected is { } e) Clipboard.SetText(e.Text); });
        menu.Items.Add(new Separator());
        Add("Export to CSV...", ExportCsv, needsRow: false);
        Add("Open History Folder", () =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(HistoryRecorder.FilePath)!);
            System.Diagnostics.Process.Start("explorer.exe", "\"" + Path.GetDirectoryName(HistoryRecorder.FilePath) + "\"");
        }, needsRow: false);
        return menu;
    }

    private void Refresh()
    {
        try
        {
            var since = Periods[_period].Since(DateTime.Now)?.ToUniversalTime();
            var found = HistoryRecorder.History.Search(_search.Text, MaxShown, since);
            var keep = Selected?.Id;
            var outliers = HistoryRecorder.History.Outliers();
            var rows = _rows = found.Select(e => new HistoryRow(e, outliers.TryGetValue(e.Id, out var why) ? why : null)).ToList();
            var view = CollectionViewSource.GetDefaultView(rows);
            var sorted = _grid.Columns.FirstOrDefault(c => c.SortDirection is not null);
            var direction = sorted?.SortDirection;
            _grid.ItemsSource = view;
            // A new source drops the grid's sort, which would leave the runs unsorted after the next refill.
            if (sorted is not null) sorted.SortDirection = direction;
            Arrange(view);
            ApplyFilters();
            var again = rows.FirstOrDefault(r => keep is { Length: > 0 } && r.Entry.Id == keep) ?? view.Cast<HistoryRow>().FirstOrDefault();
            _grid.SelectedItem = again;
            if (again is null) _preview.Show("");
            UpdatePeriodText();
        }
        catch (Exception ex)
        {
            Log.Error("The query history could not be shown.", ex);
        }
    }

    private void ExportCsv()
    {
        try
        {
            var rows = (_grid.ItemsSource as ICollectionView)?.Cast<HistoryRow>().Select(r => r.Entry).ToList() ?? new List<HistoryEntry>();
            var dialog = new Microsoft.Win32.SaveFileDialog { Filter = "CSV files (*.csv)|*.csv", FileName = $"query-history-{DateTime.Now:yyyyMMdd-HHmm}.csv" };
            if (dialog.ShowDialog() != true) return;
            File.WriteAllText(dialog.FileName, QueryHistory.ToCsv(rows), new UTF8Encoding(true));
        }
        catch (Exception ex)
        {
            Log.Error("The query history could not be exported.", ex);
        }
    }

    private void ClearAll()
    {
        if (MessageBox.Show("Delete the whole query history? This cannot be undone.", "Didyma", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        try
        {
            HistoryRecorder.History.Clear();
        }
        catch (Exception ex)
        {
            Log.Error("The query history could not be cleared.", ex);
        }
    }

    private void OpenSelected()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (Selected is not { } entry) return;
        try
        {
            ServiceCache.ScriptFactory.CreateNewBlankScript(ScriptType.Sql);
            if (Package.GetGlobalService(typeof(DTE)) is DTE dte && dte.ActiveDocument?.Selection is EnvDTE.TextSelection selection)
            {
                selection.Insert(entry.Text, (int)vsInsertFlags.vsInsertFlagsInsertAtStart);
            }
        }
        catch (Exception ex)
        {
            Log.Error("The query could not be opened in a new window.", ex);
        }
    }

    private void InsertSelected()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (Selected is not { } entry) return;
        try
        {
            if (Pocket.EditorTracker.LastFocused is { } view)
            {
                view.TextBuffer.Insert(view.Caret.Position.BufferPosition.Position, entry.Text);
            }
        }
        catch (Exception ex)
        {
            Log.Error("The query could not be inserted.", ex);
        }
    }
}
