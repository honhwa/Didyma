using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Forms.Integration;
using Microsoft.SqlServer.Management.UI.Grid;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using Didyma.Core.Results;
using Didyma.Core.Settings;
using Didyma.Ssms.Options;
using Cursors = System.Windows.Input.Cursors;
using DockStyle = System.Windows.Forms.DockStyle;
using TabPage = System.Windows.Forms.TabPage;

namespace Didyma.Ssms.ResultsGrid;

/// <summary>
/// The strip under a Results page: MAX, MIN, AVG, SUM, COUNT and DISTINCT of the cells selected in
/// whichever grid of the page changed selection or got focus last. Computed off the UI thread; a
/// newer selection cancels the one before. Clicking a value copies it. By default it is there under
/// every grid, saying what to select until something is; the options can limit it to selections of
/// several cells or turn it off.
/// </summary>
internal sealed class AggregatesBar
{
    // Dragging a selection fires a change per cell crossed; only the one the mouse rests on is computed.
    private const int SettleMilliseconds = 80;

    private readonly ElementHost _host;
    private readonly StackPanel _items = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    private CancellationTokenSource? _pending;
    private GridControl? _grid;

    public AggregatesBar(TabPage page)
    {
        _host = new ElementHost { Dock = DockStyle.Bottom, Height = page.LogicalToDeviceUnits(22), Visible = false, TabStop = false, Child = Chrome() };
        // Added last, so WinForms docks it before the page's Fill panel: it takes the bottom edge, the grids the rest.
        page.Controls.Add(_host);
    }

    /// <summary>No grid of the page is shown yet: the page is new, or a run disposed the grids it had.</summary>
    public bool Idle => _grid is null;

    public void Show(GridControl grid, BlockOfCellsCollection? blocks, GridInternals internals, JoinableTaskFactory jtf)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _pending?.Cancel();
        _grid = grid;
        var settings = UserSettings.Current;
        var selection = settings.AggregatesBar == AggregatesBarMode.Never ? null : GridSelection.Capture(grid, blocks, internals);
        if (selection is null || (settings.AggregatesBar == AggregatesBarMode.MultipleCells && selection.IsSingleCell))
        {
            if (settings.AggregatesBar == AggregatesBarMode.Always) ShowPlaceholder();
            else _host.Visible = false;
            return;
        }

        var cancellation = _pending = new CancellationTokenSource();
#pragma warning disable VSSDK007 // fire and forget: a newer selection cancels it, and failures are logged
        _ = jtf.RunAsync(async () =>
        {
            try
            {
                await Task.Delay(SettleMilliseconds, cancellation.Token);
                var result = await Task.Run(() => CellAggregates.Compute(selection.Cells(), cancellationToken: cancellation.Token), cancellation.Token);
                await jtf.SwitchToMainThreadAsync(cancellation.Token);
                Render(result, settings.AggregatesDecimals);
                _host.Visible = true;
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                ResultsGridIntegration.Report(ex);
            }
        });
#pragma warning restore VSSDK007
    }

    /// <summary>Hides the bar when the grid it shows goes away (the next run disposes the grids).</summary>
    public void Forget(GridControl grid)
    {
        if (_grid != grid) return;
        _pending?.Cancel();
        _grid = null;
        _host.Visible = false;
    }

    private UIElement Chrome()
    {
        var chrome = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(8, 0, 8, 0), Child = _items, Focusable = false };
        chrome.SetResourceReference(Border.BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        chrome.SetResourceReference(Border.BorderBrushProperty, EnvironmentColors.ToolWindowBorderBrushKey);
        chrome.SetResourceReference(TextElement.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        chrome.SetResourceReference(TextElement.FontFamilyProperty, VsFonts.EnvironmentFontFamilyKey);
        chrome.SetResourceReference(TextElement.FontSizeProperty, VsFonts.EnvironmentFontSizeKey);
        return chrome;
    }

    private void ShowPlaceholder()
    {
        _items.Children.Clear();
        _items.Children.Add(new TextBlock { Text = "Select cells for SUM, AVG, MIN, MAX, COUNT and DISTINCT", Opacity = 0.65, VerticalAlignment = VerticalAlignment.Center });
        _host.Visible = true;
    }

    private void Render(CellAggregates result, int decimals)
    {
        _items.Children.Clear();
        if (result.NumericCount > 0)
        {
            Add("MAX", CellAggregates.Format(result.Max!.Value, decimals));
            Add("MIN", CellAggregates.Format(result.Min!.Value, decimals));
            if (result.Average is { } average) Add("AVG", CellAggregates.Format(average, decimals));
            if (result.Sum is { } sum) Add("SUM", CellAggregates.Format(sum, decimals));
        }
        else if (result.MaxDate is not null)
        {
            Add("MAX", result.MaxDate);
            Add("MIN", result.MinDate!);
        }

        Add("COUNT", result.Count.ToString(CultureInfo.InvariantCulture));
        Add("DISTINCT", result.Distinct.ToString(CultureInfo.InvariantCulture));
        if (result.NullCount > 0) Add("NULL", result.NullCount.ToString(CultureInfo.InvariantCulture));
        if (result.Capped)
        {
            _items.Children.Add(new TextBlock { Text = $"(first {CellAggregates.MaxCells.ToString("N0", CultureInfo.InvariantCulture)} cells)", Opacity = 0.65, VerticalAlignment = VerticalAlignment.Center });
        }
    }

    private void Add(string label, string value)
    {
        var text = new TextBlock { Text = value, FontWeight = FontWeights.SemiBold, Cursor = Cursors.Hand, ToolTip = "Click to copy" };
        // The value stays in the text colour; the accent and an underline on hover say it can be clicked.
        text.MouseEnter += (_, _) => { text.Foreground = Brand.AccentBrush; text.TextDecorations = TextDecorations.Underline; };
        text.MouseLeave += (_, _) => { text.ClearValue(TextBlock.ForegroundProperty); text.TextDecorations = null; };
        text.MouseLeftButtonUp += (_, _) => Copy(value);

        // A minimum width per item, so the values keep their places while a selection grows.
        var item = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 18, 0), MinWidth = 76, VerticalAlignment = VerticalAlignment.Center };
        item.Children.Add(new TextBlock { Text = label + ":", Opacity = 0.6, Margin = new Thickness(0, 0, 6, 0) });
        item.Children.Add(text);
        _items.Children.Add(item);
    }

    private void Copy(string value)
    {
        try
        {
            Clipboard.SetText(value);
            _grid?.Focus(); // Ctrl+C and the arrow keys keep working on the grid
        }
        catch (Exception ex)
        {
            // The clipboard can be held by another program for a moment; the user can click again.
            Log.Info($"The value could not be copied: {ex.Message}");
        }
    }
}
