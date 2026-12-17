using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.ComponentModel.Composition;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;
using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion;
using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion.Data;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Utilities;
using Didyma.Core.Catalog;
using Didyma.Core.Completion;
using Didyma.Core.Matching;
using Didyma.Ssms.Catalog;
using Didyma.Ssms.Options;

namespace Didyma.Ssms.Completion;

[Export(typeof(ICompletionPresenterProvider))]
[Name("Didyma presenter")]
[ContentType("SQL")]
[Order(Before = "default")]
internal sealed class SqlCompletionPresenterProvider : ICompletionPresenterProvider
{
    public const string AnchorLayerName = "DidymaCompletionAnchor";

#pragma warning disable CS0649, CS0169 // MEF reads the attributes of this field; it is never assigned
    /// <summary>A layer in text coordinates the list is placed against, so zoom, DPI and scrolling are WPF's to handle.</summary>
    [Export(typeof(AdornmentLayerDefinition))]
    [Name(AnchorLayerName)]
    [Order(After = PredefinedAdornmentLayers.Caret)]
    private AdornmentLayerDefinition? _anchorLayer;
#pragma warning restore CS0649, CS0169

    public CompletionPresenterOptions Options { get; } = new(SqlCompletionPresenter.PageRows);

    public ICompletionPresenter GetOrCreate(ITextView textView) =>
        textView.Properties.GetOrCreateSingletonProperty(() => new SqlCompletionPresenter((IWpfTextView)textView));
}

/// <summary>
/// Our own drawing of the completion list: a window of rows around the selection with the
/// matched letters highlighted, the selected table's columns beside it, and filter buttons and a
/// position counter underneath. The session still owns the keys, filtering and commit; this only
/// draws what it is given and reports clicks back.
/// </summary>
internal sealed class SqlCompletionPresenter : ICompletionPresenter, IDisposable
{
    /// <summary>Rows moved by Page Up and Page Down.</summary>
    public const int PageRows = 12;

    private const double RowHeight = 18;

    /// <summary>From the list's left edge to its text: the row's accent border, the icon column and the chrome border.</summary>
    private const double TextIndent = 26;

    private readonly IWpfTextView _view;
    private readonly Popup _popup;
    private readonly ScaleTransform _scale = new(1, 1);
    private readonly StackPanel _rows = new();
    private readonly Border _details = new() { Padding = new Thickness(8, 3, 8, 4), MaxWidth = 380 };
    private readonly StackPanel _filters = new() { Orientation = Orientation.Horizontal };
    private readonly TextBlock _status = new() { VerticalAlignment = VerticalAlignment.Center, Opacity = 0.6, Margin = new Thickness(8, 0, 0, 0) };
    private readonly Border _scrollThumb = new() { Width = 3, CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top };
    private readonly Grid _list = new();
    private CompletionPresentationViewModel? _model;
    private int _first;
    private int _visibleRows = PageRows;
    private UIElement? _anchor;
    private bool _nudge;
    private CompletionCandidate? _shown;

    public SqlCompletionPresenter(IWpfTextView view)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _view = view;
        _scrollThumb.Background = Brand.AccentBrush;
        _popup = new Popup
        {
            AllowsTransparency = true,
            StaysOpen = true,
            Focusable = false,
            Placement = PlacementMode.Bottom, // under the word, or above it when the screen ends
            Child = BuildChrome(),
        };
    }

    public event EventHandler<CompletionFilterChangedEventArgs>? FiltersChanged;
    public event EventHandler<CompletionItemSelectedEventArgs>? CompletionItemSelected;
    public event EventHandler<CompletionItemEventArgs>? CommitRequested;
    public event EventHandler<CompletionClosedEventArgs>? CompletionClosed;

    public void Open(IAsyncCompletionSession session, CompletionPresentationViewModel presentation)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _first = 0;
        var settings = UserSettings.Current;
        _visibleRows = settings.ListRows;
        _list.Width = settings.ListWidth;
        Update(session, presentation);
        _view.LayoutChanged += OnLayoutChanged;
        if (Application.Current is { } app) app.Deactivated += OnAppDeactivated;
        _popup.IsOpen = true;
    }

    public void Update(IAsyncCompletionSession session, CompletionPresentationViewModel presentation)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _model = presentation;
        try
        {
            Render(presentation);
            Position();
        }
        catch (Exception ex)
        {
            Log.Error("The completion list could not be drawn.", ex);
        }
    }

    public void Close()
    {
        _view.LayoutChanged -= OnLayoutChanged;
        if (Application.Current is { } app) app.Deactivated -= OnAppDeactivated;
        _popup.IsOpen = false;
        _model = null;
    }

    /// <summary>Switching to another program closes the list: a popup would otherwise float over that program.</summary>
    private void OnAppDeactivated(object sender, EventArgs e)
    {
        _popup.IsOpen = false;
        RaiseClosed();
    }

    public void Dispose() => Close();

    private void OnLayoutChanged(object sender, TextViewLayoutChangedEventArgs e) => Position();

    private UIElement BuildChrome()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var list = _list;
        list.Children.Add(_rows);
        list.Children.Add(_scrollThumb);
        list.MouseWheel += (_, e) =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
            {
                // Ctrl+wheel sizes the list itself, and the size is kept.
                var settings = UserSettings.Current.Clone();
                settings.ListFollowsZoom = false;
                settings.ListZoom = (int)Math.Round(_scale.ScaleX * 100) + (e.Delta > 0 ? 10 : -10);
                UserSettings.Save(settings);
                if (_model is not null) Render(_model);
            }
            else
            {
                Move(e.Delta > 0 ? -3 : 3);
            }

            e.Handled = true;
        };

        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_details, 1);
        _details.BorderThickness = new Thickness(1, 0, 0, 0);
        _details.SetResourceReference(Border.BorderBrushProperty, EnvironmentColors.ToolWindowBorderBrushKey);
        body.Children.Add(list);
        body.Children.Add(_details);

        var footer = new DockPanel { Margin = new Thickness(4, 2, 6, 2), LastChildFill = false };
        var brand = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        brand.Children.Add(Brand.Mark(12));
        brand.Children.Add(new TextBlock { Text = " " + PackageIds.DisplayName, FontFamily = Brand.Font, FontWeight = FontWeights.Bold, Foreground = Brand.AccentBrush, VerticalAlignment = VerticalAlignment.Center });
        DockPanel.SetDock(brand, Dock.Right);
        var grip = ResizeGrip();
        DockPanel.SetDock(grip, Dock.Right);
        footer.Children.Add(_filters);
        footer.Children.Add(_status);
        footer.Children.Add(grip);
        footer.Children.Add(brand);
        var footerBorder = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Child = footer };
        footerBorder.SetResourceReference(Border.BorderBrushProperty, EnvironmentColors.ToolWindowBorderBrushKey);

        var stack = new DockPanel();
        var stripe = new Border { Height = 2, Background = Brand.Stripe };
        DockPanel.SetDock(stripe, Dock.Top);
        DockPanel.SetDock(footerBorder, Dock.Bottom);
        stack.Children.Add(stripe);
        stack.Children.Add(footerBorder);
        stack.Children.Add(body);

        var chrome = new Border
        {
            CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 12, 12), // room for the shadow
            Child = stack,
            LayoutTransform = _scale,
            Effect = new DropShadowEffect { BlurRadius = 10, ShadowDepth = 2, Opacity = 0.35 },
            ClipToBounds = false,
        };
        chrome.SetResourceReference(Border.BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        chrome.SetResourceReference(Border.BorderBrushProperty, EnvironmentColors.ToolWindowBorderBrushKey);
        chrome.SetResourceReference(TextElement.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        chrome.SetResourceReference(TextElement.FontFamilyProperty, VsFonts.EnvironmentFontFamilyKey);
        chrome.SetResourceReference(TextElement.FontSizeProperty, VsFonts.EnvironmentFontSizeKey);
        // Monochrome icons (key, index, tag) are drawn dark unless told the background, which leaves them unseen in a dark theme.
        chrome.SetResourceReference(ImageThemingUtilities.ImageBackgroundColorProperty, EnvironmentColors.ToolWindowBackgroundColorKey);
        return chrome;
    }

    private void Render(CompletionPresentationViewModel model)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var items = model.ItemList;
        var count = items?.Count ?? 0;
        var selected = count == 0 ? -1 : Math.Max(0, Math.Min(model.SelectedItemIndex, count - 1));
        if (selected >= 0)
        {
            if (selected < _first) _first = selected;
            if (selected >= _first + _visibleRows) _first = selected - _visibleRows + 1;
        }

        _first = Math.Max(0, Math.Min(_first, Math.Max(0, count - _visibleRows)));
        var typed = (model.ApplicableToSpan.GetText(_view.TextSnapshot) ?? "").TrimStart('[', '"', '@').TrimEnd(']', '"');

        _rows.Children.Clear();
        for (var i = _first; i < Math.Min(count, _first + _visibleRows); i++)
        {
            _rows.Children.Add(Row(items![i].CompletionItem, typed, i == selected, model.UseSoftSelection));
        }

        // A thin bar on the right shows where the window is in a long list.
        var total = Math.Max(1, count);
        _scrollThumb.Visibility = count > _visibleRows ? Visibility.Visible : Visibility.Collapsed;
        _scrollThumb.Height = Math.Max(12, _visibleRows * RowHeight * _visibleRows / total);
        _scrollThumb.Margin = new Thickness(0, _visibleRows * RowHeight * _first / total, 1, 0);

        var current = selected >= 0 ? items![selected].CompletionItem : null;
        ShowDetails(current is not null && current.Properties.TryGetProperty(SqlCompletionSource.CandidateKey, out CompletionCandidate candidate) ? candidate : null);

        _filters.Children.Clear();
        foreach (var filter in model.Filters.IsDefault ? ImmutableArray<CompletionFilterWithState>.Empty : model.Filters)
        {
            _filters.Children.Add(FilterButton(model.Filters, filter));
        }

        _status.Text = count == 0 ? "No matches" : $"{selected + 1}/{count}";
        // A fixed size by default: following the editor's zoom made the list huge or tiny.
        var settings = UserSettings.Current;
        var zoom = settings.ListFollowsZoom ? Math.Max(0.8, Math.Min(2.0, _view.ZoomLevel / 100)) : settings.ListZoom / 100.0;
        _scale.ScaleX = _scale.ScaleY = zoom;
    }

    /// <summary>
    /// The info box of the selected item. A table's indexes are read the first time it is shown: the
    /// box is drawn at once without them and again when they are in, if the item is still selected.
    /// </summary>
    private void ShowDetails(CompletionCandidate? candidate)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _shown = candidate;
        if (candidate is not { Kind: CandidateKind.Table or CandidateKind.View, Object: { } table })
        {
            SetDetails(candidate, null);
            return;
        }

        // Runs to the end at once when the indexes are already read, so the box never flickers.
        _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
        {
            try
            {
                var indexes = CatalogStore.IndexesAsync(table);
                if (!indexes.IsCompleted) SetDetails(candidate, null);
                var list = await indexes;
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (ReferenceEquals(_shown, candidate) && _model is not null) SetDetails(candidate, list);
            }
            catch (Exception ex)
            {
                Log.Error("The indexes could not be shown.", ex);
            }
        });
    }

    private void SetDetails(CompletionCandidate? candidate, IReadOnlyList<IndexInfo>? indexes)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var details = candidate is null ? null : Description.For(candidate, indexes) as UIElement;
        _details.Child = details;
        _details.Visibility = details is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private UIElement Row(CompletionItem item, string typed, bool selected, bool soft)
    {
        var grid = new Grid { Height = RowHeight, Background = Brushes.Transparent, Cursor = Cursors.Hand };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        if (item.Icon?.ImageId is { } id)
        {
            var icon = new CrispImage { Moniker = new ImageMoniker { Guid = id.Guid, Id = id.Id }, Width = 14, Height = 14, Margin = new Thickness(5, 0, 3, 0) };
            grid.Children.Add(icon);
        }

        var name = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var text = item.DisplayText;
        var at = 0;
        foreach (var (start, length) in NameMatcher.Highlights(typed, text).OrderBy(h => h.Start))
        {
            if (start > at) name.Inlines.Add(new Run(text.Substring(at, start - at)));
            name.Inlines.Add(new Run(text.Substring(start, length)) { FontWeight = FontWeights.Bold, Foreground = Brand.AccentBrush });
            at = start + length;
        }

        if (at < text.Length) name.Inlines.Add(new Run(text.Substring(at)));
        Grid.SetColumn(name, 1);
        grid.Children.Add(name);

        if (UserSettings.Current.ClassificationMarkers &&
            item.Properties.TryGetProperty(SqlCompletionSource.CandidateKey, out CompletionCandidate candidate) &&
            candidate.Column?.Classification is { } classification)
        {
            var marker = Description.ClassificationMarker(classification);
            Grid.SetColumn(marker, 2);
            grid.Children.Add(marker);
        }

        var detail = new TextBlock { Text = item.Suffix, Opacity = 0.55, Margin = new Thickness(12, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(detail, 3);
        grid.Children.Add(detail);

        var row = new Border { Child = grid, BorderThickness = new Thickness(3, 0, 0, 0), BorderBrush = Brushes.Transparent };
        if (selected)
        {
            row.BorderBrush = Brand.AccentBrush;
            if (!soft) row.Background = Brand.SelectionBrush;
        }

        row.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount >= 2) CommitRequested?.Invoke(this, new CompletionItemEventArgs(item));
            else CompletionItemSelected?.Invoke(this, new CompletionItemSelectedEventArgs(item, false));
            e.Handled = true;
        };
        return row;
    }

    private UIElement FilterButton(ImmutableArray<CompletionFilterWithState> all, CompletionFilterWithState state)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        if (state.Filter.Image?.ImageId is { } id)
        {
            content.Children.Add(new CrispImage { Moniker = new ImageMoniker { Guid = id.Guid, Id = id.Id }, Width = 12, Height = 12 });
        }

        var button = new Border
        {
            Child = content,
            Padding = new Thickness(3, 1, 3, 1),
            Margin = new Thickness(0, 0, 3, 0),
            CornerRadius = new CornerRadius(3),
            BorderThickness = new Thickness(1),
            BorderBrush = state.IsSelected ? Brand.AccentBrush : Brushes.Transparent,
            Background = state.IsSelected ? Brand.SelectionBrush : Brushes.Transparent,
            ToolTip = $"{state.Filter.DisplayText} ({state.Filter.AccessKey})",
            Cursor = Cursors.Hand,
            Opacity = state.IsAvailable ? 1 : 0.4,
        };
        button.MouseLeftButtonDown += (_, e) =>
        {
            var toggled = all.Select(f => f.Filter == state.Filter ? f.WithSelected(!f.IsSelected) : f).ToImmutableArray();
            FiltersChanged?.Invoke(this, new CompletionFilterChangedEventArgs(toggled));
            e.Handled = true;
        };
        return button;
    }

    private void Move(int delta)
    {
        if (_model?.ItemList is not { Count: > 0 } items) return;
        var index = Math.Max(0, Math.Min(items.Count - 1, _model.SelectedItemIndex + delta));
        CompletionItemSelected?.Invoke(this, new CompletionItemSelectedEventArgs(items[index].CompletionItem, false));
    }

    /// <summary>The corner to drag: the list gets wider and longer, and keeps that size from then on.</summary>
    private UIElement ResizeGrip()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var grip = new TextBlock { Text = "\u25E2", FontSize = 9, Opacity = 0.45, Cursor = Cursors.SizeNWSE, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Bottom, ToolTip = "Drag to resize" };
        Point? from = null;
        double width = 0, height = 0;

        // In screen units, as the popup itself may move while it grows.
        Point Screen(MouseEventArgs e)
        {
            var point = grip.PointToScreen(e.GetPosition(grip));
            return PresentationSource.FromVisual(grip)?.CompositionTarget?.TransformFromDevice.Transform(point) ?? point;
        }

        grip.MouseLeftButtonDown += (_, e) =>
        {
            from = Screen(e);
            width = _list.Width;
            height = _visibleRows * RowHeight;
            grip.CaptureMouse();
            e.Handled = true;
        };
        grip.MouseMove += (_, e) =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (from is not { } start || _model is null) return;
            var now = Screen(e);
            var scale = Math.Max(0.1, _scale.ScaleX);
            _list.Width = Math.Max(240, Math.Min(1200, width + (now.X - start.X) / scale));
            var rows = (int)Math.Round((height + (now.Y - start.Y) / scale) / RowHeight);
            rows = Math.Max(4, Math.Min(40, rows));
            if (rows != _visibleRows)
            {
                _visibleRows = rows;
                Render(_model);
            }
        };
        grip.MouseLeftButtonUp += (_, e) =>
        {
            if (from is null) return;
            from = null;
            grip.ReleaseMouseCapture();
            var settings = UserSettings.Current.Clone();
            settings.ListWidth = (int)Math.Round(_list.Width);
            settings.ListRows = _visibleRows;
            UserSettings.Save(settings);
            e.Handled = true;
        };
        return grip;
    }

    /// <summary>
    /// Under the first character being completed. The list is placed against a layer that lives in
    /// the text's own coordinates, so WPF accounts for zoom, DPI and the screen edges itself.
    /// </summary>
    private void Position()
    {
        if (_model is null || _view.IsClosed || _view.TextViewLines is null) return;
        var start = _model.ApplicableToSpan.GetStartPoint(_view.TextSnapshot);
        var line = _view.TextViewLines.GetTextViewLineContainingBufferPosition(start);
        if (line is null) return;
        var bounds = line.GetCharacterBounds(start);
        if (Anchor() is not { } anchor)
        {
            // No anchor layer: the view itself, in its zoomed coordinates.
            var zoom = _view.ZoomLevel / 100;
            _popup.Placement = PlacementMode.Relative;
            _popup.PlacementTarget = _view.VisualElement;
            _popup.HorizontalOffset = (bounds.Left - _view.ViewportLeft) * zoom - TextIndent * _scale.ScaleX;
            _popup.VerticalOffset = (line.Bottom - _view.ViewportTop) * zoom + 2;
            return;
        }

        _popup.PlacementTarget = anchor;
        _popup.PlacementRectangle = new Rect(bounds.Left, line.Top, Math.Max(1, bounds.Width), line.Height);
        // WPF places a popup again only when a placement property changes; scrolling moves the layer without that.
        _nudge = !_nudge;
        _popup.HorizontalOffset = -TextIndent + (_nudge ? 0.01 : 0);
    }

    /// <summary>The anchor layer's element, found through a zero-size adornment added to it once.</summary>
    private UIElement? Anchor()
    {
        if (_anchor is not null) return _anchor;
        var probe = new Canvas { Width = 0, Height = 0, IsHitTestVisible = false };
        var layer = _view.GetAdornmentLayer(SqlCompletionPresenterProvider.AnchorLayerName);
        if (!layer.AddAdornment(AdornmentPositioningBehavior.OwnerControlled, null, null, probe, null)) return null;
        _anchor = VisualTreeHelper.GetParent(probe) as UIElement;
        if (_anchor is null) Log.Info("The completion list's anchor layer was not found; the list may open away from the caret.");
        return _anchor;
    }

    internal void RaiseClosed() => CompletionClosed?.Invoke(this, new CompletionClosedEventArgs(_view));
}
