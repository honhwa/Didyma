using System;
using System.ComponentModel.Composition;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Didyma.Core.Execution;
using Didyma.Core.Safety;
using Didyma.Ssms.Execution;
using Didyma.Ssms.Options;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Utilities;

namespace Didyma.Ssms.Safety;

[Export(typeof(IWpfTextViewMarginProvider))]
[Name(EnvironmentBar.MarginName)]
[MarginContainer(PredefinedMarginNames.Top)]
[ContentType("SQL")]
[TextViewRole(PredefinedTextViewRoles.Editable)]
internal sealed class EnvironmentBarProvider : IWpfTextViewMarginProvider
{
    [Import]
    internal IVsEditorAdaptersFactoryService Adapters { get; set; } = null!;

    public IWpfTextViewMargin CreateMargin(IWpfTextViewHost wpfTextViewHost, IWpfTextViewMargin marginContainer) =>
        new EnvironmentBar(wpfTextViewHost.TextView, Adapters);
}

/// <summary>
/// A thin bar above a query editor in the colour of its environment, with the environment,
/// server and database, and a notice when the last run left transactions open. It follows the
/// window's connection, and stays collapsed when it has nothing to say and for SQL editors that
/// are not query windows.
/// </summary>
internal sealed class EnvironmentBar : Border, IWpfTextViewMargin
{
    public const string MarginName = "Didyma environment bar";

    // A query window's frame exists by the time its editor shows; give up on views that have none.
    private const int MaxLookups = 10;

    private static readonly SolidColorBrush NoticeBrush = Frozen(Color.FromRgb(0xFF, 0xC1, 0x07));
    private static readonly SolidColorBrush NoticeTextBrush = Frozen(Color.FromRgb(0x1F, 0x1F, 0x1F));
    private static bool s_reported;

    private readonly IWpfTextView _view;
    private readonly IVsEditorAdaptersFactoryService _adapters;
    private readonly TextBlock _text = new() { FontSize = 11.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _notice = new() { FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = NoticeTextBrush };
    private readonly Border _noticePill;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private IVsWindowFrame? _frame;
    private int _lookups;
    private string _shown = "";

    public EnvironmentBar(IWpfTextView view, IVsEditorAdaptersFactoryService adapters)
    {
        _view = view;
        _adapters = adapters;
        Visibility = Visibility.Collapsed;
        Padding = new Thickness(8, 2, 8, 2);
        _text.ToolTip = "Didyma: the environment comes from Tools > Options > Didyma > Environments.";
        _noticePill = new Border
        {
            Child = _notice,
            Background = NoticeBrush,
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(6, 0, 6, 0),
            Visibility = Visibility.Collapsed,
            ToolTip = "The window's session still has open transactions after its last run: COMMIT or ROLLBACK them.",
        };
        DockPanel.SetDock(_noticePill, Dock.Right);
        var layout = new DockPanel();
        layout.Children.Add(_noticePill);
        layout.Children.Add(_text);
        Child = layout;

        // shortcut: polls the window's connection every second while the editor shows; switch to
        // ISqlEditorService.ConnectionChanged if that ever shows up in a profile.
#pragma warning disable VSTHRD010 // DispatcherTimer and WPF raise these on the UI thread
        _timer.Tick += (_, _) => Refresh();
#pragma warning restore VSTHRD010
        _view.VisualElement.IsVisibleChanged += OnEditorVisibleChanged;
    }

    public FrameworkElement VisualElement => this;

    public double MarginSize => ActualHeight;

    public bool Enabled => true;

    public ITextViewMargin? GetTextViewMargin(string marginName) => marginName == MarginName ? this : null;

    public void Dispose()
    {
        _timer.Stop();
        _view.VisualElement.IsVisibleChanged -= OnEditorVisibleChanged;
    }

    private void OnEditorVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (_view.VisualElement.IsVisible && (_frame is not null || _lookups < MaxLookups))
        {
            Refresh();
            _timer.Start();
        }
        else
        {
            _timer.Stop();
        }
    }

    private void Refresh()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            if (_frame is null)
            {
                if (++_lookups > MaxLookups)
                {
                    _timer.Stop();
                    return;
                }

                _frame = _adapters.GetViewAdapter(_view) is { } adapter ? QueryWindows.FrameOf(adapter) : null;
                if (_frame is null) return;
            }

            var settings = UserSettings.Current;
            var window = QueryWindows.Window(_frame);
            var info = settings.EnvironmentBar && window is not null ? QueryWindows.Connection(window) : null;
            var database = info is null ? "" : QueryWindows.Database(info);
            var environment = info is null ? null : EnvironmentRules.Match(settings.Environments, info.ServerName, database);
            var text = environment is { } env ? $"{env.ToString().ToUpperInvariant()}   {info!.ServerName}{(database.Length > 0 ? " / " + database : "")}" : "";
            var notice = window is not null && RunWatcher.OpenTransactions(window) is { } open ? RunNotices.OpenTransactions(open) : "";
            if (text + "\n" + notice == _shown) return;

            _shown = text + "\n" + notice;
            _text.Text = text;
            _notice.Text = notice;
            _noticePill.Visibility = notice.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (environment is { } shown)
            {
                Background = EnvironmentStyle.Background(shown);
                _text.Foreground = EnvironmentStyle.Foreground(shown);
            }
            else
            {
                SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
                _text.SetResourceReference(TextBlock.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
            }

            Visibility = text.Length > 0 || notice.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            _timer.Stop();
            if (s_reported) return;
            s_reported = true;
            Log.Error("The environment bar could not read the query window's connection.", ex);
        }
    }

    private static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
