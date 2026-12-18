using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Didyma.Core.Navigation;
using Didyma.Ssms.Pocket;
using Microsoft.VisualStudio.Threading;
using TaskScheduler = System.Threading.Tasks.TaskScheduler;

namespace Didyma.Ssms.Navigation;

/// <summary>Didyma › Document Outline: the query window's regions and statements as a tree; a click goes there.</summary>
[Guid("5b0f5d3e-27c4-4a3b-9a41-6f0d2b8c7e19")]
public sealed class OutlineWindow : ToolWindowPane
{
    public OutlineWindow() : base(null)
    {
        Caption = "Document Outline";
        Content = new OutlineControl();
    }
}

internal sealed class OutlineControl : DockPanel
{
    private readonly TreeView _tree = new() { BorderThickness = new Thickness(0), Padding = new Thickness(2, 4, 2, 4) };
    private readonly TextBlock _empty = new() { Margin = new Thickness(10), TextWrapping = TextWrapping.Wrap, Text = "Open a query window to see its outline." };
    private readonly DispatcherTimer _delay = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private IWpfTextView? _view;
    private int _version;

    public OutlineControl()
    {
        Brand.Apply(this);
        SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        _tree.SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        _tree.SetResourceReference(Control.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        _empty.SetResourceReference(TextBlock.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        Children.Add(_empty);
        Children.Add(_tree);

        _delay.Tick += (_, _) => { _delay.Stop(); Rebuild(); };
        EditorTracker.FocusChanged += Track;
        IsVisibleChanged += (_, _) => { if (IsVisible) Track(); };
        _tree.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || _tree.SelectedItem is not TreeViewItem { Tag: OutlineItem item }) return;
            GoTo(item);
            e.Handled = true;
        };
    }

    /// <summary>Follows the query window that has focus, and its edits while the outline is shown.</summary>
    private void Track()
    {
        if (EditorTracker.LastFocused is { } view && !ReferenceEquals(view, _view))
        {
            if (_view is not null) _view.TextBuffer.PostChanged -= OnChanged;
            _view = view;
            _view.TextBuffer.PostChanged += OnChanged;
            _view.Closed += (_, _) => { if (ReferenceEquals(_view, view)) { view.TextBuffer.PostChanged -= OnChanged; _view = null; Show(null); } };
        }

        Rebuild();
    }

    private void OnChanged(object sender, EventArgs e)
    {
        if (!IsVisible) return;
        _delay.Stop();
        _delay.Start();
    }

    private void Rebuild()
    {
        if (_view is null || !IsVisible) return;
        var text = _view.TextSnapshot.GetText();
        var version = ++_version;
        _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
        {
            try
            {
                await TaskScheduler.Default;
                var items = Outline.Build(text);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (version == _version) Show(items);
            }
            catch (Exception ex)
            {
                Log.Error("The document outline could not be built.", ex);
            }
        });
    }

    private void Show(IReadOnlyList<OutlineItem>? items)
    {
        _tree.Items.Clear();
        foreach (var item in items ?? Array.Empty<OutlineItem>()) _tree.Items.Add(Node(item));
        _empty.Visibility = _tree.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _tree.Visibility = _tree.Items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (_view is not null && _tree.Items.Count == 0) _empty.Text = "No statements in this query window yet.";
    }

    private TreeViewItem Node(OutlineItem item)
    {
        var label = new TextBlock
        {
            Text = item.Label,
            FontWeight = item.IsRegion || item.Label.StartsWith("CREATE", StringComparison.Ordinal) || item.Label.StartsWith("ALTER", StringComparison.Ordinal) ? FontWeights.SemiBold : FontWeights.Normal,
            FontStyle = item.IsRegion ? FontStyles.Italic : FontStyles.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        var node = new TreeViewItem { Header = label, Tag = item, IsExpanded = true, ToolTip = item.Label };
        node.MouseLeftButtonUp += (_, e) =>
        {
            // Handled here, so the items that hold this one do not move the caret again.
            GoTo(item);
            e.Handled = true;
        };
        foreach (var child in item.Children) node.Items.Add(Node(child));
        return node;
    }

    private void GoTo(OutlineItem item)
    {
        if (_view is null || _view.IsClosed) return;
        var snapshot = _view.TextSnapshot;
        var point = new SnapshotPoint(snapshot, Math.Min(item.Start, snapshot.Length));
        _view.Selection.Clear();
        _view.Caret.MoveTo(point);
        _view.ViewScroller.EnsureSpanVisible(new SnapshotSpan(point, 0), EnsureSpanVisibleOptions.AlwaysCenter);
        _view.VisualElement.Focus();
    }
}
