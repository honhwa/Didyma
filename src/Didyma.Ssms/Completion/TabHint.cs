using System;
using System.ComponentModel.Composition;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Utilities;

namespace Didyma.Ssms.Completion;

[Export(typeof(IWpfTextViewCreationListener))]
[ContentType("SQL")]
[TextViewRole(PredefinedTextViewRoles.Editable)]
internal sealed class TabHintProvider : IWpfTextViewCreationListener
{
    public const string LayerName = "DidymaTabHint";

#pragma warning disable CS0649, CS0169 // MEF reads the attributes of this field; it is never assigned
    [Export(typeof(AdornmentLayerDefinition))]
    [Name(LayerName)]
    [Order(After = PredefinedAdornmentLayers.Caret)]
    private AdornmentLayerDefinition? _layer;
#pragma warning restore CS0649, CS0169

    [Import]
    internal IAsyncCompletionBroker Broker { get; set; } = null!;

    public void TextViewCreated(IWpfTextView textView) =>
        textView.Properties.GetOrCreateSingletonProperty(() => new TabHint(textView, Broker));
}

/// <summary>
/// A small badge under the caret saying what Tab will do there ("Tab ⇥ write the 17 columns"),
/// shown a moment after the caret stops so it never flickers while typing.
/// </summary>
internal sealed class TabHint
{
    private readonly IWpfTextView _view;
    private readonly IAsyncCompletionBroker _broker;
    private readonly IAdornmentLayer _layer;
    private readonly DispatcherTimer _timer;

    public TabHint(IWpfTextView view, IAsyncCompletionBroker broker)
    {
        _view = view;
        _broker = broker;
        _layer = view.GetAdornmentLayer(TabHintProvider.LayerName);
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += (_, _) =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Show();
        };
        view.Caret.PositionChanged += Restart;
        view.TextBuffer.Changed += Restart;
        view.LostAggregateFocus += Hide;
        view.Closed += (_, _) =>
        {
            _timer.Stop();
            view.Caret.PositionChanged -= Restart;
            view.TextBuffer.Changed -= Restart;
            view.LostAggregateFocus -= Hide;
        };
    }

    private void Restart(object sender, EventArgs e)
    {
        _layer.RemoveAllAdornments();
        _timer.Stop();
        _timer.Start();
    }

    private void Hide(object sender, EventArgs e)
    {
        _timer.Stop();
        _layer.RemoveAllAdornments();
    }

    private void Show()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _timer.Stop();
        try
        {
            if (!Options.UserSettings.Current.TabHint || _view.IsClosed || !_view.HasAggregateFocus || _broker.IsCompletionActive(_view)) return;
            var edit = TabExpansion.Compute(_view);
            if (edit is null || string.IsNullOrEmpty(edit.Hint)) return;

            var caret = _view.Caret.Position.BufferPosition;
            var line = _view.TextViewLines.GetTextViewLineContainingBufferPosition(caret);
            if (line is null) return;

            var label = new TextBlock { Text = "Tab ⇥  " + edit.Hint, FontSize = Math.Max(11, _view.FormattedLineSource.DefaultTextProperties.FontRenderingEmSize * 0.8) };
            label.SetResourceReference(TextBlock.ForegroundProperty, EnvironmentColors.ToolTipTextBrushKey);
            var badge = new Border
            {
                CornerRadius = new CornerRadius(3),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(6, 1, 6, 2),
                Child = label,
            };
            badge.SetResourceReference(Border.BackgroundProperty, EnvironmentColors.ToolTipBrushKey);
            badge.SetResourceReference(Border.BorderBrushProperty, EnvironmentColors.ToolTipBorderBrushKey);
            Canvas.SetLeft(badge, _view.Caret.Left);
            Canvas.SetTop(badge, line.Bottom + 2);
            _layer.AddAdornment(AdornmentPositioningBehavior.TextRelative, line.Extent, null, badge, null);
        }
        catch (Exception ex)
        {
            Log.Error("The Tab hint could not be shown.", ex);
        }
    }
}
