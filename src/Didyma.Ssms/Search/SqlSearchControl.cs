using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using Didyma.Core.Catalog;
using Didyma.Core.Completion;
using Didyma.Core.Navigation;
using Didyma.Core.Scripting;
using Didyma.Core.Search;
using Didyma.Ssms.Navigation;
using Didyma.Ssms.Options;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.Management.UI.VSIntegration.ObjectExplorer;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Task = System.Threading.Tasks.Task;

namespace Didyma.Ssms.Search;

/// <summary>
/// SQL Search's face: the search box with how to match, what to search (server, databases, types, names or code), the
/// results, and the selected object's code with every match marked. Results come as you type, from the server's code
/// index and the catalog's names; while those are still being read, they grow by themselves.
/// </summary>
internal sealed class SqlSearchControl : UserControl
{
    // Whole word, Wildcards, Regex: on is violet, whatever the theme.
    private static readonly Style Switch = (Style)XamlReader.Parse(@"
<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='ToggleButton'>
  <Setter Property='Margin' Value='4,0,0,0' />
  <Setter Property='Cursor' Value='Hand' />
  <Setter Property='Template'>
    <Setter.Value>
      <ControlTemplate TargetType='ToggleButton'>
        <Border x:Name='Box' CornerRadius='3' BorderThickness='1' BorderBrush='#408C8C8C' Background='Transparent' Padding='8,2,8,3'>
          <ContentPresenter VerticalAlignment='Center' />
        </Border>
        <ControlTemplate.Triggers>
          <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Box' Property='BorderBrush' Value='#8C7BFF' /></Trigger>
          <Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='Box' Property='BorderBrush' Value='#8C7BFF' /></Trigger>
          <Trigger Property='IsChecked' Value='True'>
            <Setter TargetName='Box' Property='Background' Value='#508C7BFF' />
            <Setter TargetName='Box' Property='BorderBrush' Value='#8C7BFF' />
          </Trigger>
        </ControlTemplate.Triggers>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>");

    private static readonly (string Label, MatchOn On)[] Places = { ("Names and code", MatchOn.Both), ("Names", MatchOn.Name), ("Code", MatchOn.Code) };

    private readonly TextBox _search = new() { Padding = new Thickness(4, 4, 22, 4), VerticalContentAlignment = VerticalAlignment.Center };
    private readonly ToggleButton _wholeWord, _wildcards, _regex;
    private readonly TextBlock _serverText = Centered(), _databasesText = Centered(), _typesText = Centered(), _placeText = Centered();
    private readonly TextBlock _hint = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 520, Margin = new Thickness(20), Opacity = 0.75, IsHitTestVisible = false };
    private readonly TextBlock _title = new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = FontWeights.SemiBold };
    private readonly TextBlock _position = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 4, 0) };
    private readonly TextBlock _status = Centered(), _indexing = Centered();
    private readonly Button _showAll = new() { Content = "Show all", Padding = new Thickness(6, 0, 6, 1), Margin = new Thickness(8, 0, 0, 0), BorderThickness = new Thickness(0), Background = Brushes.Transparent, Foreground = Brand.AccentBrush, Cursor = Cursors.Hand, Visibility = Visibility.Collapsed };
    private readonly DataGrid _grid = new() { SelectionMode = DataGridSelectionMode.Extended };
    private readonly CodeView _code = new();
    private readonly StackPanel _previewButtons = new() { Orientation = Orientation.Horizontal };
    private readonly DispatcherTimer _searchDelay = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly DispatcherTimer _previewDelay = new() { Interval = TimeSpan.FromMilliseconds(60) };
    private readonly DispatcherTimer _watch = new() { Interval = TimeSpan.FromMilliseconds(700) };

    private SearchServer? _server;
    private HashSet<string>? _databases; // null: every one
    private HashSet<string>? _types; // labels of CodeKinds.Groups; null: every one
    private MatchOn _place = MatchOn.Both;
    private string? _uncapped; // the text whose results are shown without the per-database limit
    private CancellationTokenSource? _searching, _previewing;
    private SearchQuery? _shown; // what the rows answer
    private List<SearchRow> _rows = new();
    private (SearchRow Row, SearchQuery Pattern)? _previewed;
    private IReadOnlyList<DatabaseCatalog> _catalogs = Array.Empty<DatabaseCatalog>();
    private volatile bool _indexChanged;

    public SqlSearchControl()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        FontFamily = Brand.Font;
        Brand.Apply(this);
        SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        // Lets the icons follow a dark theme.
        SetResourceReference(ImageThemingUtilities.ImageBackgroundColorProperty, EnvironmentColors.ToolWindowBackgroundColorKey);

        _wholeWord = Toggle("Whole word", "Only where the text stands on its own: Leg does not find FlightLeg");
        _wildcards = Toggle("Wildcards", "* stands for any text on a line, ? for one character, [abc] for one of these");
        _regex = Toggle("Regex", "The text is a .NET regular expression");
        _wildcards.Checked += (_, _) => _regex.IsChecked = false;
        _regex.Checked += (_, _) => _wildcards.IsChecked = false;

        var root = new Grid();
        foreach (var row in new[] { GridLength.Auto, new GridLength(3, GridUnitType.Star), GridLength.Auto, new GridLength(2, GridUnitType.Star), GridLength.Auto })
        {
            root.RowDefinitions.Add(new RowDefinition { Height = row, MinHeight = row.IsStar ? 80 : 0 });
        }

        void Place(UIElement element, int row)
        {
            Grid.SetRow(element, row);
            root.Children.Add(element);
        }

        Place(Filters(), 0);
        BuildGrid();
        Place(_grid, 1);
        Place(_hint, 1);
        var splitter = new GridSplitter { Height = 5, HorizontalAlignment = HorizontalAlignment.Stretch, ResizeDirection = GridResizeDirection.Rows };
        splitter.SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBorderBrushKey);
        Place(splitter, 2);
        Place(Preview(), 3);
        Place(StatusLine(), 4);
        Content = root;

        AutomationProperties.SetName(_search, "Search text");
        _search.TextChanged += (_, _) =>
        {
            _searchDelay.Stop();
            _searchDelay.Start();
        };
        _search.PreviewKeyDown += OnSearchKey;
        _searchDelay.Tick += (_, _) =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Search();
        };
        _previewDelay.Tick += (_, _) =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            _previewDelay.Stop();
            ShowPreview();
        };
        _watch.Tick += (_, _) =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Watch();
        };
        IsVisibleChanged += (_, _) =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            _watch.IsEnabled = IsVisible;
            if (!IsVisible) return;
            if (_server is null) UseDefaultServer();
            Search();
        };
        ShowFilters();
    }

    /// <summary>Searches the server of the last query window (or Object Explorer) from now on.</summary>
    public void UseDefaultServer()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (SearchServers.Default() is { } server) Use(server);
    }

    /// <summary>Puts the caret in the search box, with <paramref name="text"/> in it when there is one, and searches at once.</summary>
    public void Begin(string? text)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (text is not null)
        {
            _search.Text = text;
            _regex.IsChecked = _wildcards.IsChecked = false;
            Search();
        }

        // After the shell has given the window its focus.
#pragma warning disable VSTHRD001 // on the UI thread already: only later, not elsewhere
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(FocusSearch));
#pragma warning restore VSTHRD001
    }

    public void Close()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _watch.Stop();
        _searching?.Cancel();
        _previewing?.Cancel();
        if (_server is not null) _server.Index.Changed -= OnIndexChanged;
        _code.Close();
    }

    /// <summary>The window's keys that SSMS would otherwise take: F8 and Shift+F8 go through the matches, Ctrl+F to the search box.</summary>
    public bool HandleKey(Key key)
    {
        if (key == Key.F8 && (Keyboard.Modifiers & ~ModifierKeys.Shift) == 0)
        {
            Step(Keyboard.Modifiers == ModifierKeys.Shift ? -1 : 1);
            return true;
        }

        if (key != Key.F || Keyboard.Modifiers != ModifierKeys.Control) return false;
        FocusSearch();
        return true;
    }

    private SearchRow? Selected => _grid.SelectedItem as SearchRow;

    private void FocusSearch()
    {
        _search.Focus();
        _search.SelectAll();
    }

    private static TextBlock Centered() => new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };

    private ToggleButton Toggle(string text, string tip)
    {
        var button = new ToggleButton { Content = text, ToolTip = tip, Style = Switch };
        button.SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        void Changed(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Search();
        }

        button.Checked += Changed;
        button.Unchecked += Changed;
        return button;
    }

    private UIElement Filters()
    {
        var switches = new StackPanel { Orientation = Orientation.Horizontal };
        switches.Children.Add(_wholeWord);
        switches.Children.Add(_wildcards);
        switches.Children.Add(_regex);
        var top = new DockPanel { Margin = new Thickness(8, 7, 8, 0) };
        DockPanel.SetDock(switches, Dock.Right);
        top.Children.Add(switches);
        top.Children.Add(WindowParts.SearchBox(_search, "Search names and code"));

        var filters = new WrapPanel();
        void Add(ImageMoniker icon, TextBlock text, string tip, Action<FrameworkElement> show)
        {
            var button = WindowParts.ToolButton(icon, text, tip);
            button.Margin = new Thickness(0, 0, 8, 0);
            button.Click += (_, _) => show(button);
            filters.Children.Add(button);
        }

        Add(KnownMonikers.DataServer, _serverText, "The server to search", ShowServers);
        Add(KnownMonikers.Database, _databasesText, "The databases to search", ShowDatabases);
        Add(KnownMonikers.Filter, _typesText, "The types of object to search", ShowTypes);
        Add(KnownMonikers.Search, _placeText, "Search names, code or both", ShowPlaces);

        var refresh = WindowParts.ToolButton(KnownMonikers.Refresh, null, "Read what changed on the server now");
        AutomationProperties.SetName(refresh, "Refresh");
        refresh.Click += (_, _) =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            RefreshNow();
        };
        var bottom = new DockPanel { Margin = new Thickness(3, 5, 8, 5) };
        DockPanel.SetDock(refresh, Dock.Right);
        bottom.Children.Add(refresh);
        bottom.Children.Add(filters);

        var panel = new StackPanel();
        panel.Children.Add(top);
        panel.Children.Add(bottom);
        return panel;
    }

    private UIElement Preview()
    {
        void Add(ImageMoniker icon, string name, string tip, Action click)
        {
            var button = WindowParts.ToolButton(icon, null, tip);
            AutomationProperties.SetName(button, name);
            button.Click += (_, _) => click();
            _previewButtons.Children.Add(button);
        }

        _previewButtons.Children.Add(_position);
        Add(KnownMonikers.FindPrevious, "Previous match", "Previous match (Shift+F8)", () => Step(-1));
        Add(KnownMonikers.FindNext, "Next match", "Next match (F8)", () => Step(1));
        Add(KnownMonikers.OpenFile, "Open", "Open in a new query window at this line (Enter)", OpenSelected);
        _previewButtons.Visibility = Visibility.Hidden;

        var bar = new DockPanel { Margin = new Thickness(8, 3, 6, 3) };
        DockPanel.SetDock(_previewButtons, Dock.Right);
        bar.Children.Add(_previewButtons);
        bar.Children.Add(_title);
        var panel = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        panel.Children.Add(bar);
        panel.Children.Add(_code);
        return panel;
    }

    private UIElement StatusLine()
    {
        _showAll.Click += (_, _) =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            _uncapped = _search.Text;
            Search();
        };
        _indexing.Opacity = 0.8;
        var line = new DockPanel { Margin = new Thickness(8, 3, 8, 4), LastChildFill = false };
        DockPanel.SetDock(_status, Dock.Left);
        DockPanel.SetDock(_showAll, Dock.Left);
        DockPanel.SetDock(_indexing, Dock.Right);
        line.Children.Add(_status);
        line.Children.Add(_showAll);
        line.Children.Add(_indexing);
        return line;
    }

    private void BuildGrid()
    {
        WindowParts.Style(_grid);
        AutomationProperties.SetName(_grid, "Results");
        var icon = new FrameworkElementFactory(typeof(CrispImage));
        icon.SetValue(WidthProperty, 16.0);
        icon.SetValue(HeightProperty, 16.0);
        icon.SetBinding(CrispImage.MonikerProperty, new Binding(nameof(SearchRow.Icon)));
        _grid.Columns.Add(new DataGridTemplateColumn { Width = 28, CanUserResize = false, CanUserSort = false, CellTemplate = new DataTemplate { VisualTree = icon } });
        _grid.Columns.Add(WindowParts.TextColumn("Object", nameof(SearchRow.Object), new DataGridLength(3, DataGridLengthUnitType.Star), 160));
        _grid.Columns.Add(WindowParts.TextColumn("Schema", nameof(SearchRow.Schema), new DataGridLength(70), 40));
        _grid.Columns.Add(WindowParts.TextColumn("Database", nameof(SearchRow.Database), new DataGridLength(115), 60));
        _grid.Columns.Add(WindowParts.TextColumn("Type", nameof(SearchRow.Type), new DataGridLength(105), 60));
        _grid.Columns.Add(WindowParts.TextColumn("Matches on", nameof(SearchRow.MatchesOn), new DataGridLength(80), 50));
        _grid.Columns.Add(WindowParts.TextColumn("Hits", nameof(SearchRow.Hits), new DataGridLength(45), 40, alignRight: true));
        var line = WindowParts.TextColumn("Line", nameof(SearchRow.LineText), new DataGridLength(48), 40, alignRight: true);
        line.SortMemberPath = nameof(SearchRow.Line);
        _grid.Columns.Add(line);
        _grid.Columns.Add(WindowParts.TextColumn("Code", nameof(SearchRow.Detail), new DataGridLength(4, DataGridLengthUnitType.Star), 160));

        _grid.SelectionChanged += (_, _) =>
        {
            _previewDelay.Stop();
            _previewDelay.Start();
        };
        _grid.MouseDoubleClick += (_, e) =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(_grid, source) is DataGridRow) OpenSelected();
        };
        _grid.PreviewKeyDown += (_, e) =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (e.Key == Key.Enter) OpenSelected();
            else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control) CopyRows();
            else return;
            e.Handled = true;
        };
        _grid.ContextMenu = RowMenu();
    }

    private ContextMenu RowMenu()
    {
        var menu = WindowParts.Menu();
        void Add(string text, string? keys, Action action)
        {
            var item = new MenuItem { Header = text, InputGestureText = keys ?? "" };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }

        Add("Open", "Enter", OpenSelected);
        Add("Select in Object Explorer", null, SelectInObjectExplorer);
        menu.Items.Add(new Separator());
        Add("Copy Name", null, () =>
        {
            if (Selected is not null) SetClipboard(string.Join("\r\n", _grid.SelectedItems.Cast<SearchRow>().Select(r => r.FullName)));
        });
        Add("Copy Rows", "Ctrl+C", CopyRows);
        menu.Opened += (_, _) =>
        {
            foreach (var item in menu.Items.OfType<MenuItem>()) item.IsEnabled = Selected is not null;
        };
        return menu;
    }

    // Down and Up walk the results without leaving the search box; Enter opens the selected one.
    private void OnSearchKey(object sender, KeyEventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        // Enter right after typing searches first: the rows still answer the text before.
        if (e.Key == Key.Enter && _searchDelay.IsEnabled) Search();
        else if (e.Key == Key.Enter) OpenSelected();
        else if (e.Key is Key.Down or Key.Up && _grid.Items.Count > 0)
        {
            var index = Math.Max(0, Math.Min(_grid.Items.Count - 1, _grid.SelectedIndex + (e.Key == Key.Down ? 1 : -1)));
            _grid.SelectedIndex = index;
            _grid.ScrollIntoView(_grid.Items[index]);
        }
        else return;
        e.Handled = true;
    }

    private void Use(SearchServer server)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (_server?.Connection.Key != server.Connection.Key)
        {
            if (_server is not null) _server.Index.Changed -= OnIndexChanged;
            server.Index.Changed += OnIndexChanged;
            _databases = null;
            _shown = null;
        }

        _server = server;
        server.Catalog.PrefetchAll();
        ShowFilters();
    }

    /// <summary>Raised off the UI thread; what came in is picked up by the next <see cref="Watch"/>. A percentage is no news for the results.</summary>
    private void OnIndexChanged(string database)
    {
        if (_server is { } server && server.Index.State(database).Status != IndexStatus.Loading) _indexChanged = true;
    }

    /// <summary>While the window shows: searches again when more of the server is in, and keeps the indexing note current.</summary>
    private void Watch()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (_server is null)
        {
            UseDefaultServer();
            if (_server is not null) Search();
            return;
        }

        var catalogs = _server.Catalog.LoadedDatabases;
        if (_indexChanged || !catalogs.SequenceEqual(_catalogs))
        {
            _indexChanged = false;
            _catalogs = catalogs;
            Search();
        }

        ShowIndexing();
    }

    private SearchQuery Query()
    {
        var mode = _regex.IsChecked == true ? PatternMode.Regex : _wildcards.IsChecked == true ? PatternMode.Wildcards : PatternMode.Plain;
        var kinds = _types is null ? null : CodeKinds.Groups.Where(g => _types.Contains(g.Label)).SelectMany(g => g.Kinds).ToList();
        var databases = _databases is null ? null : new HashSet<string>(_databases, StringComparer.OrdinalIgnoreCase);
        return new SearchQuery(_search.Text, mode, _wholeWord.IsChecked == true, _place, kinds, databases, _uncapped == _search.Text ? 0 : UserSettings.Current.SqlSearchPerDatabaseLimit);
    }

    private void Search()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _searchDelay.Stop();
        _searching?.Cancel();
        if (_uncapped != _search.Text) _uncapped = null;
        ShowIndexing();
        if (_server is not { } server)
        {
            Clear("Select a server in Object Explorer or open a query window, and search all its databases here.");
            return;
        }

        // Reads what changed since the last look, at most once a minute per database.
        Run("refresh the code index", () => server.Index.RefreshAsync(_databases?.ToList(), force: false, CancellationToken.None));

        if (string.IsNullOrWhiteSpace(_search.Text))
        {
            Clear("Type to search tables, columns, views, procedures, functions, triggers, constraints and SQL Agent job steps.\n\nEnter opens a result at the matching line, F8 goes to its next match.");
            return;
        }

        var query = Query();
        var searching = _searching = new CancellationTokenSource();
        Run("search", async () =>
        {
            try
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var result = await Task.Run(() => Find(server, query, searching.Token), searching.Token);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(searching.Token);
                Fill(query, result, watch.Elapsed);
            }
            catch (OperationCanceledException)
            {
                // Typed on.
            }
        });
    }

    /// <summary>One search over what is in memory now, the query window's database first.</summary>
    private static SearchResult Find(SearchServer server, SearchQuery query, CancellationToken ct)
    {
        var index = server.Index;
        var names = (query.Databases ?? index.Databases)
            .OrderBy(d => !string.Equals(d, server.Connection.Database, StringComparison.OrdinalIgnoreCase))
            .ThenBy(d => d, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        var loaded = server.Catalog.LoadedDatabases.ToDictionary(d => d.Name, StringComparer.OrdinalIgnoreCase);
        // Databases picked by name are asked for; all of them come in the background.
        var catalogs = names.Select(n => query.Databases is not null ? server.Catalog.GetDatabase(n) : loaded.TryGetValue(n, out var c) ? c : null).OfType<DatabaseCatalog>().ToList();
        // One not read yet still holds its place in the order.
        var indexes = names.Select(n => index.Get(n) ?? new CodeIndex(n, Array.Empty<CodeObject>(), default, 0)).ToList();
        if (query.Databases is null) indexes.Add(new CodeIndex(ServerIndex.JobsKey, index.Jobs, default, 0));
        return CodeSearch.Find(indexes, catalogs.SelectMany(index.NameOnly), query, ct);
    }

    private void Fill(SearchQuery query, SearchResult result, TimeSpan took)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (result.Error is not null)
        {
            Clear(result.Error);
            return;
        }

        var newQuery = _shown is null || Pattern(_shown) != Pattern(query);
        _shown = query;
        var hidden = result.TruncatedPerDatabase.Values.Sum();
        _status.Text = $"{Count(result.Hits.Count, "result")} in {Math.Max(1, took.TotalMilliseconds):N0} ms" + (hidden == 0 ? "" : $", {hidden:N0} more not shown");
        _showAll.Visibility = hidden == 0 ? Visibility.Collapsed : Visibility.Visible;
        _hint.Text = result.Hits.Count > 0 ? "" : $"Nothing found for \u201C{query.Text}\u201D." + (Pending() > 0 ? "\nThe server is still being read; results appear here as it comes in." : "");
        if (!newQuery && result.Hits.Count == _rows.Count && result.Hits.Zip(_rows, (hit, row) => ReferenceEquals(hit.Object, row.Hit.Object) && hit.MatchKind == row.Hit.MatchKind).All(same => same)) return;

        var selected = newQuery ? null : Selected;
        var scroll = newQuery ? 0 : ScrollViewerOf(_grid)?.VerticalOffset ?? 0;
        var sorted = _grid.Columns.FirstOrDefault(c => c.SortDirection is not null);
        var direction = sorted?.SortDirection;
        _rows = result.Hits.Select(h => new SearchRow(h)).ToList();
        var view = new ListCollectionView(_rows);
        // A new source drops the grid's sort; one the user chose stays until they choose another.
        if (sorted is not null) view.SortDescriptions.Add(new SortDescription(sorted.SortMemberPath, direction!.Value));
        _grid.ItemsSource = view;
        if (sorted is not null) sorted.SortDirection = direction;
        _grid.SelectedItem = (selected is null ? null : _rows.FirstOrDefault(selected.Same)) ?? view.Cast<object>().FirstOrDefault();
        ScrollViewerOf(_grid)?.ScrollToVerticalOffset(scroll);
        if (_rows.Count == 0) ClearPreview();
    }

    /// <summary>No results, and why.</summary>
    private void Clear(string hint)
    {
        _shown = null;
        _rows = new List<SearchRow>();
        _grid.ItemsSource = _rows;
        _hint.Text = hint;
        _status.Text = "";
        _showAll.Visibility = Visibility.Collapsed;
        ClearPreview();
    }

    private void ClearPreview()
    {
        _previewing?.Cancel();
        _previewed = null;
        _title.Text = "";
        _previewButtons.Visibility = Visibility.Hidden;
        _code.Show("", Array.Empty<(int, int)>(), 0);
    }

    private void ShowPreview()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (Selected is not { } row || _shown is not { } query || _server is not { } server) return;
        // The same object read again without a change: the match being looked at stays.
        if (Previews(row, query)) return;
        _previewing?.Cancel();
        var previewing = _previewing = new CancellationTokenSource();
        Run("show the code", async () =>
        {
            try
            {
                var (text, matches, current) = await Task.Run(() => Render(server, row.Hit, query, row.Hit.Object), previewing.Token);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(previewing.Token);
                _previewed = (row, Pattern(query));
                _title.Text = $"{row.FullName}   {row.Type}";
                _title.ToolTip = row.FullName;
                _previewButtons.Visibility = Visibility.Visible;
                _code.Show(text, matches, current);
                ShowPosition();
            }
            catch (OperationCanceledException)
            {
                // Another row was selected meanwhile.
            }
        });
    }

    /// <summary>What decides which text matches, without where it is searched.</summary>
    private static SearchQuery Pattern(SearchQuery query) => query with { Kinds = null, Databases = null, PerDatabaseLimit = 0 };

    private bool Previews(SearchRow row, SearchQuery query) =>
        _previewed is { } p && ReferenceEquals(p.Row.Hit.Object, row.Hit.Object) && p.Row.InCode == row.InCode && p.Pattern == Pattern(query);

    /// <summary>
    /// What an object reads as, every match in it, and the one to start at: its code; for a table, view or column without
    /// code, a CREATE TABLE from the catalog, at the column's own line.
    /// </summary>
    private static (string Text, IReadOnlyList<(int Start, int Length)> Matches, int Current) Render(SearchServer server, SearchHit hit, SearchQuery query, CodeObject o)
    {
        var text = CodeScript.Create(o);
        var from = 0;
        var searched = 0; // where the object itself starts, after the comment line Didyma writes over it
        if (text is null)
        {
            var table = o.Kind == CodeKind.Column ? CodeScript.TableOf(o) : o.Name;
            var catalog = server.Catalog.LoadedDatabases.FirstOrDefault(d => string.Equals(d.Name, o.Database, StringComparison.OrdinalIgnoreCase));
            if (o.Kind is CodeKind.Table or CodeKind.Column && catalog?.Find(o.Schema, table) is { } found)
            {
                text = found.Kind == ObjectKind.Table
                    ? TableScript.Create(found, catalog.ForeignKeys)
                    : $"-- Columns of the view {SqlIdentifier.Quote(found.Schema)}.{SqlIdentifier.Quote(found.Name)}\n" + string.Join("\n", found.Columns.Select(c => $"    {SqlIdentifier.Quote(c.Name)} {c.Type}"));
                searched = text.StartsWith("--", StringComparison.Ordinal) ? text.IndexOf('\n') + 1 : 0;
                from = o.Kind == CodeKind.Column ? Math.Max(0, text.IndexOf($"\n    {SqlIdentifier.Quote(o.Name)} ", StringComparison.OrdinalIgnoreCase)) : 0;
            }
            else
            {
                text = server.Index.State(o.Database).Status is IndexStatus.Ready
                    ? "-- The code cannot be read: it is encrypted, or this login may not see it."
                    : "-- The code of this database has not been read yet.";
            }
        }

        var matches = CodeSearch.Matches(text, query).Where(m => m.Start >= searched).ToList();
        var current = 0;
        while (current < matches.Count - 1 && matches[current].Start < from) current++;
        return (text, matches, current);
    }

    private void Step(int by)
    {
        if (_code.MatchCount == 0) return;
        _code.GoTo(_code.Current + by);
        ShowPosition();
    }

    private void ShowPosition() => _position.Text = _code.MatchCount == 0 ? "" : $"{_code.Current + 1:N0} of {_code.MatchCount:N0}";

    private void OpenSelected()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (Selected is not { } row || _server is not { } server || _shown is not { } query) return;
        // The match the preview stands on, when it shows this row.
        var match = Previews(row, query) ? _code.Current : -1;
        Run("open the object", async () =>
        {
            var o = row.Hit.Object;
            var module = o.Kind is CodeKind.View or CodeKind.Procedure or CodeKind.Function or CodeKind.Trigger;
            if (module)
            {
                // To edit, the code must be the server's own of now, not the index's of up to a minute ago.
                await Task.WhenAny(server.Index.RefreshAsync(new[] { o.Database }, force: true, CancellationToken.None), Task.Delay(TimeSpan.FromSeconds(5)));
                var now = server.Index.Get(o.Database)?.Objects.FirstOrDefault(x => o.ObjectId == 0 ? x.Kind == o.Kind && x.Schema == o.Schema && x.Name == o.Name : x.ObjectId == o.ObjectId);
                if (now is null && server.Index.State(o.Database).Status == IndexStatus.Ready)
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    GoToDefinitionCommand.Status($"{row.FullName} is no longer on the server.");
                    return;
                }

                o = now ?? o;
            }

            var (text, matches, first) = await Task.Run(() => Render(server, row.Hit, query, o));
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (module && o.Definition is null)
            {
                GoToDefinitionCommand.Status($"The code of {row.FullName} cannot be read: it is encrypted, or this login may not see it.");
                return;
            }

            var at = matches.Count == 0 ? 0 : matches[Math.Min(match < 0 ? first : match, matches.Count - 1)].Start;
            var line = text.Take(at).Count(c => c == '\n') + 1;
            GoToDefinitionCommand.Open(o.Database.Length == 0 ? null : o.Database, module ? Definitions.AsAlter(text) : text, server.Info, line);
        });
    }

    private void SelectInObjectExplorer()
    {
        if (Selected is not { } row || _server is not { } server) return;
        Run("select the object in Object Explorer", async () =>
        {
            var name = await Task.Run(() => ServerNameAsync(server.Connection.ConnectionString));
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var urn = CodeScript.Urn(name, row.Hit.Object);
            if (urn is null)
            {
                GoToDefinitionCommand.Status($"SQL Search cannot find a {row.Type.ToLowerInvariant()} in Object Explorer.");
                return;
            }

            var explorer = Package.GetGlobalService(typeof(IObjectExplorerService)) as IObjectExplorerService;
            if (explorer?.FindNode(urn) is not { } node)
            {
                GoToDefinitionCommand.Status($"{row.FullName} is not in Object Explorer. Connect Object Explorer to {server.Connection.ServerName}, or refresh it.");
                return;
            }

            (Package.GetGlobalService(typeof(EnvDTE.DTE)) as EnvDTE.DTE)?.ExecuteCommand("View.ObjectExplorer");
            explorer.SynchronizeTree(node);
        });
    }

    /// <summary>The name the server gives itself, which Object Explorer's paths start with; "." and aliases are only how it is reached.</summary>
    private static async System.Threading.Tasks.Task<string> ServerNameAsync(string connectionString)
    {
        using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        using var command = new SqlCommand("SELECT CAST(SERVERPROPERTY('ServerName') AS nvarchar(256))", connection);
        return await command.ExecuteScalarAsync().ConfigureAwait(false) as string ?? "";
    }

    private void CopyRows()
    {
        var rows = _grid.Items.Cast<SearchRow>().Where(_grid.SelectedItems.Contains).ToList();
        if (rows.Count == 0) return;
        var text = new StringBuilder("Object\tSchema\tDatabase\tType\tMatches on\tHits\tLine\tCode\r\n");
        foreach (var r in rows)
        {
            text.Append(string.Join("\t", r.Object, r.Schema, r.Database, r.Type, r.MatchesOn, r.Hits.ToString(CultureInfo.CurrentCulture), r.Line == 0 ? "" : r.Line.ToString(CultureInfo.CurrentCulture), r.Detail.Replace('\t', ' '))).Append("\r\n");
        }

        SetClipboard(text.ToString());
    }

    private static void SetClipboard(string text)
    {
        try
        {
            Clipboard.SetText(text);
        }
        catch (ExternalException ex)
        {
            Log.Info($"The clipboard is in use by another program: {ex.Message}");
        }
    }

    private void RefreshNow()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (_server is not { } server) return;
        Run("refresh the code index", () => server.Index.RefreshAsync(_databases?.ToList(), force: true, CancellationToken.None));
        server.Catalog.Refresh((_databases ?? (IEnumerable<string>)server.Index.Databases).Append(SchemaChanges.DatabaseList));
        ShowIndexing();
    }

    private void ShowFilters()
    {
        _serverText.Text = (_server?.Connection.ServerName ?? "No server") + "  \u25BE";
        _databasesText.Text = Picked(_databases, "All databases", "databases") + "  \u25BE";
        _typesText.Text = Picked(_types, "All types", "types") + "  \u25BE";
        _placeText.Text = Places.First(p => p.On == _place).Label + "  \u25BE";
    }

    private static string Picked(HashSet<string>? picked, string all, string many) =>
        picked is null ? all : picked.Count == 1 ? picked.First() : $"{picked.Count} {many}";

    private void ShowServers(FrameworkElement anchor)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var servers = SearchServers.All();
        var menu = WindowParts.Menu(anchor);
        foreach (var server in servers)
        {
            // Two logins on one server are told apart by their user.
            var twice = servers.Count(s => s.Connection.ServerName == server.Connection.ServerName) > 1;
            var item = new MenuItem { Header = new TextBlock { Text = server.Connection.ServerName + (twice ? $" ({(string.IsNullOrEmpty(server.Info.UserName) ? "Windows" : server.Info.UserName)})" : "") }, IsCheckable = true, IsChecked = server.Connection.Key == _server?.Connection.Key };
            item.Click += (_, _) =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                Use(server);
                Search();
            };
            menu.Items.Add(item);
        }

        if (servers.Count == 0) menu.Items.Add(new MenuItem { Header = "Select a server in Object Explorer or open a query window", IsEnabled = false });
        menu.IsOpen = true;
    }

    private void ShowDatabases(FrameworkElement anchor)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (_server is { } server) ShowTicks(anchor, "All databases", server.Index.Databases.OrderBy(d => d, StringComparer.CurrentCultureIgnoreCase).ToList(), _databases, picked => _databases = picked);
    }

    private void ShowTypes(FrameworkElement anchor)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        ShowTicks(anchor, "All types", CodeKinds.Groups.Select(g => g.Label).ToList(), _types, picked => _types = picked);
    }

    private void ShowPlaces(FrameworkElement anchor)
    {
        var menu = WindowParts.Menu(anchor);
        foreach (var (label, on) in Places)
        {
            var item = new MenuItem { Header = label, IsCheckable = true, IsChecked = on == _place };
            item.Click += (_, _) =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                _place = on;
                ShowFilters();
                Search();
            };
            menu.Items.Add(item);
        }

        menu.IsOpen = true;
    }

    /// <summary>A menu that stays open while values are ticked. With "all" on, the first value ticked is searched alone; with none left, all are again.</summary>
    private void ShowTicks(FrameworkElement anchor, string allText, IReadOnlyList<string> values, HashSet<string>? picked, Action<HashSet<string>?> pick)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var menu = WindowParts.Menu(anchor);
        var all = new MenuItem { Header = allText, IsCheckable = true, IsChecked = picked is null, StaysOpenOnClick = true };
        // A TextBlock, so an underscore in a name is shown rather than taken as an access key.
        var items = values.Select(v => new MenuItem { Header = new TextBlock { Text = v }, Tag = v, IsCheckable = true, IsChecked = picked?.Contains(v) == true, StaysOpenOnClick = true }).ToList();

        void Apply()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var ticked = items.Where(i => i.IsChecked).Select(i => (string)i.Tag).ToList();
            var every = ticked.Count == 0 || ticked.Count == items.Count;
            if (every) items.ForEach(i => i.IsChecked = false);
            all.IsChecked = every;
            pick(every ? null : new HashSet<string>(ticked, StringComparer.OrdinalIgnoreCase));
            ShowFilters();
            Search();
        }

        all.Click += (_, _) =>
        {
            items.ForEach(i => i.IsChecked = false);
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

    /// <summary>The databases in scope whose names or code are still being read.</summary>
    private int Pending()
    {
        if (_server is not { } server) return 0;
        var loaded = new HashSet<string>(server.Catalog.LoadedDatabases.Select(d => d.Name), StringComparer.OrdinalIgnoreCase);
        return (_databases ?? (IEnumerable<string>)server.Index.Databases).Count(d => !loaded.Contains(d) || server.Index.State(d).Status is IndexStatus.NotStarted or IndexStatus.Loading);
    }

    private void ShowIndexing()
    {
        _indexing.ToolTip = null;
        if (_server is not { } server)
        {
            _indexing.Text = "";
            return;
        }

        var databases = (_databases ?? (IEnumerable<string>)server.Index.Databases).ToList();
        var pending = Pending();
        if (databases.Count == 0 || pending > 0)
        {
            var loading = databases.Select(d => (Name: d, State: server.Index.State(d))).FirstOrDefault(d => d.State.Status == IndexStatus.Loading);
            _indexing.Text = databases.Count == 0 ? "Reading the list of databases\u2026"
                : $"Reading {Count(databases.Count, "database")}, {databases.Count - pending:N0} done" + (loading.Name is null ? "\u2026" : $" ({loading.Name} {loading.State.Percent} %)");
            return;
        }

        var unread = databases.Append(ServerIndex.JobsKey)
            .Select(d => (Name: d == ServerIndex.JobsKey ? "SQL Agent jobs" : d, State: server.Index.State(d)))
            .Where(d => d.State.Status is IndexStatus.Failed or IndexStatus.Denied)
            .Select(d => $"{d.Name}: {(d.State.Status == IndexStatus.Denied ? "this login may not read it" : d.State.Message)}")
            .ToList();
        _indexing.Text = Count(databases.Count, "database") + (unread.Count == 0 ? "" : $", {unread.Count:N0} not read \u24D8");
        if (unread.Count > 0) _indexing.ToolTip = string.Join("\n", unread.Take(30));
    }

    private static string Count(int count, string one) => count == 1 ? "1 " + one : $"{count:N0} {one}s";

    private static ScrollViewer? ScrollViewerOf(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if ((child as ScrollViewer ?? ScrollViewerOf(child)) is { } found) return found;
        }

        return null;
    }

    /// <summary>Runs an action the window does not wait for; a failure is logged and said in the status line.</summary>
    private void Run(string what, Func<Task> action)
    {
#pragma warning disable VSSDK007 // fire and forget: failures are logged
        _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
        {
            try
            {
                await action();
            }
            catch (Exception ex)
            {
                Log.Error($"SQL Search could not {what}.", ex);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                _status.Text = $"Could not {what}: {ex.Message}";
            }
        });
#pragma warning restore VSSDK007
    }
}
