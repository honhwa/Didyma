using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Didyma.Core.Assistant;
using Didyma.Core.Catalog;
using Didyma.Core.Completion;
using Didyma.Core.Insights;
using Didyma.Core.Navigation;
using Didyma.Core.Safety;
using Didyma.Core.Search;
using Didyma.Ssms.Catalog;
using Didyma.Ssms.Editor;
using Didyma.Ssms.Execution;
using Didyma.Ssms.Insights;
using Didyma.Ssms.Options;
using Didyma.Ssms.Pocket;
using Didyma.Ssms.ResultsGrid;
using Didyma.Ssms.Search;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.Management.UI.VSIntegration;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Threading;

namespace Didyma.Ssms.Assistant;

/// <summary>
/// The assistant's tools acting on SSMS: the query window that last had focus (its text, selection,
/// connection and last run), its server's catalogs, and runs through SSMS's own Query.Execute.
/// Editor, DTE and grid work happens on the UI thread; SQL and catalog waits happen off it. Every
/// method completes off the UI thread, so its callers' continuations never land on it.
/// </summary>
internal sealed class SsmsAssistantHost : IAssistantHost
{
    private const string NoWindow = "No query window is open", NotConnected = "The query window is not connected";
    private static readonly TimeSpan RunWait = TimeSpan.FromSeconds(60), CatalogWait = TimeSpan.FromSeconds(5);

    // UI thread only. An id is never reused in the session, so a closed window's id finds nothing.
    private static readonly ConditionalWeakTable<object, string> s_ids = new();
    private static readonly Dictionary<string, WeakReference<IWpfTextView>> s_views = new();
    private static int s_lastId;

    /// <summary>Each window's last assistant write and its buffer version right after it, for the panel's Undo. UI thread only.</summary>
    private static readonly Dictionary<string, (string Sql, int Version)> s_writes = new();

    /// <summary>SSMS's result for each window's last run since the assistant started, and whether the assistant started that run.</summary>
    private static readonly ConditionalWeakTable<object, StrongBox<(string Result, bool ByAssistant)>> s_results = new();

    /// <param name="Editor">SSMS's SqlScriptEditorControl, the object RunWatcher and the internals key on.</param>
    private sealed record QueryWindow(IWpfTextView View, IVsWindowFrame Frame, ISqlToolsWindowWithConnectionState Editor);

    // Subscribed before any RunAsync's own handler, so for the assistant's run that handler marks it afterwards.
    static SsmsAssistantHost() =>
        RunWatcher.Completed += (editor, elapsed, result) => Remember(editor, result, byAssistant: false);

    public async Task<EditorState?> ReadEditorAsync()
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        try
        {
            if (EditorTracker.LastFocused is not { } view || Open(view) is not { } window) return null;

            var id = IdOf(window.Editor, view);
            var text = view.TextSnapshot.GetText();
            var caret = view.Caret.Position.BufferPosition.Position;
            var selection = view.Selection.IsEmpty ? null : view.Selection.StreamSelectionSpan.SnapshotSpan.GetText();
            var info = QueryWindows.Connection(window.Editor);
            var database = info is null ? "" : QueryWindows.Database(info);
            var environment = info is null ? null : EnvironmentRules.Match(UserSettings.Current.Environments, info.ServerName, database);
            var run = RunWatcher.IsRunning(window.Editor) ? default : ReadRun(window.Editor);
            var byAssistant = s_results.TryGetValue(window.Editor, out var seen) && seen.Value.ByAssistant;
            await TaskScheduler.Default; // splitting a long script and parsing the Messages stay off the UI thread

            var statement = StatementSplitter.At(text, caret);
            return new EditorState(id, info?.ServerName, database.Length > 0 ? database : null, text, selection,
                statement is null ? null : text.Substring(statement.Start, statement.End - statement.Start),
                run.Result is { } result ? RunOutcome.FromSsms(result, run.Messages, run.Shapes) : null, environment, byAssistant);
        }
        finally
        {
            await TaskScheduler.Default;
        }
    }

    public async Task<bool> WriteSqlAsync(string windowId, string sql, WriteMode mode)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        try
        {
            if (Window(windowId) is not { View: var view }) return false;

            var snapshot = view.TextSnapshot;
            var caret = view.Caret.Position.BufferPosition.Position;
            var statement = StatementSplitter.At(snapshot.GetText(), caret);
            var text = sql.Replace("\r\n", "\n").Replace("\n", Environment.NewLine);
            var prefix = "";
            Span target;
            switch (mode)
            {
                case WriteMode.ReplaceSelection:
                    target = view.Selection.StreamSelectionSpan.SnapshotSpan.Span;
                    break;
                case WriteMode.ReplaceStatement:
                    target = statement is null ? new Span(caret, 0) : Span.FromBounds(statement.Start, statement.End);
                    break;
                case WriteMode.ReplaceAll:
                    target = new Span(0, snapshot.Length);
                    break;
                default:
                    // On new lines after the line the caret's statement ends on, a blank line between.
                    var line = snapshot.GetLineFromPosition(statement?.End ?? caret);
                    target = new Span(line.End, 0);
                    if (line.GetText().Trim().Length > 0) prefix = Environment.NewLine + Environment.NewLine;
                    break;
            }

            ITextSnapshot after;
            try
            {
                using var edit = view.TextBuffer.CreateEdit();
                if (!edit.Replace(target, prefix + text)) return false; // a read-only region
                after = edit.Apply();
                if (edit.Canceled) return false;
            }
            catch (InvalidOperationException)
            {
                return false; // the buffer is read-only or in another edit
            }

            s_writes[windowId] = (sql, after.Version.VersionNumber);
            var written = new SnapshotSpan(after, target.Start + prefix.Length, text.Length);
            view.Selection.Select(written, isReversed: false);
            view.Caret.MoveTo(written.End);
            view.ViewScroller.EnsureSpanVisible(written);
            return true;
        }
        finally
        {
            await TaskScheduler.Default;
        }
    }

    public async Task<RunOutcome?> RunAsync(string windowId, string statement, CancellationToken ct)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
        Action<object, TimeSpan, string>? onCompleted = null;
        try
        {
            if (Window(windowId) is not { } window) return Failed(NoWindow);
            if (QueryWindows.Connection(window.Editor) is null) return Failed(NotConnected);
            if (RunWatcher.IsRunning(window.Editor)) return Failed("A query is already running in this query window");

            var completed = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            onCompleted = (editor, elapsed, result) =>
            {
                if (!ReferenceEquals(editor, window.Editor)) return;
                Remember(editor, result, byAssistant: true);
                completed.TrySetResult(result);
            };
            RunWatcher.Completed += onCompleted;
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(RunWait);
            using var waited = wait.Token.Register(() => completed.TrySetResult(null));

            // Query.Execute runs in the active document, which is also the window RunWatcher picks up. The statement is
            // found after Show, which can let the user's typing in, so the span selected is the text as it is now.
            ErrorHandler.ThrowOnFailure(window.Frame.Show());
            if (StatementSplitter.Find(window.View.TextSnapshot.GetText(), statement) is not { } span) return Failed("The statement is no longer in the query window");
            EditorCommandFilter.Execute(window.View, Span.FromBounds(span.Start, span.End));

            var outcome = await completed.Task;
            ct.ThrowIfCancellationRequested();
            if (outcome is null) return null; // still running after 60 seconds

            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
            var run = ReadRun(window.Editor);
            return RunOutcome.FromSsms(outcome, run.Messages, run.Shapes);
        }
        finally
        {
            RunWatcher.Completed -= onCompleted;
            await TaskScheduler.Default;
        }
    }

    public async Task<IReadOnlyList<DatabaseCatalog>> CatalogsAsync(string windowId, CancellationToken ct)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
        try
        {
            var window = Window(windowId) ?? throw new InvalidOperationException(NoWindow);
            if (Snapshot(window) is not { } snapshot) return Array.Empty<DatabaseCatalog>();
            await TaskScheduler.Default;

            var server = CatalogStore.For(snapshot);
            server.PrefetchAll(); // the other databases, in the background behind completion's reads
            var current = snapshot.Database is { } name ? server.GetDatabase(name) : null;
            if (current is null && snapshot.Database is not null)
            {
                await server.WaitForPendingAsync(CatalogWait, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                current = server.GetDatabase(snapshot.Database);
            }

            // The current database first (R1), then every other one already read; none is waited for. The rest come by name
            // only, so find_objects still offers them as databases.
            var others = server.LoadedDatabases
                .Where(d => current is null || !string.Equals(d.Name, current.Name, StringComparison.OrdinalIgnoreCase))
                .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var catalogs = current is null ? others : new[] { current }.Concat(others).ToList();
            var known = new HashSet<string>(catalogs.Select(d => d.Name), StringComparer.OrdinalIgnoreCase);
            catalogs.AddRange((server.Databases ?? Array.Empty<string>()).Where(name => !known.Contains(name)).OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .Select(name => new DatabaseCatalog(name, Array.Empty<DbObject>(), Array.Empty<ForeignKey>())));
            return catalogs;
        }
        finally
        {
            await TaskScheduler.Default;
        }
    }

    public async Task<IReadOnlyList<SampleValue>> SampleValuesAsync(string windowId, string table, string column, CancellationToken ct)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
        try
        {
            var window = Window(windowId) ?? throw new InvalidOperationException(NoWindow);
            var snapshot = Snapshot(window) ?? throw new InvalidOperationException(NotConnected);
            await TaskScheduler.Default;

            var parts = SqlIdentifier.Parts(table);
            if (parts.Count > 3 || parts[parts.Count - 1].Length == 0) throw new ArgumentException($"{table} is not a one-, two- or three-part name");
            var builder = new SqlConnectionStringBuilder(snapshot.ConnectionString) { ConnectTimeout = 5 };
            // The table's own database (Azure SQL Database reaches no other); a shorter name is in the window's.
            var database = parts.Count == 3 && parts[0].Length > 0 ? parts[0] : snapshot.Database;
            if (database is not null) builder.InitialCatalog = database;

            using var connection = new SqlConnection(builder.ConnectionString);
            await connection.OpenAsync(ct).ConfigureAwait(false);
            using DbCommand command = connection.CreateCommand(); // DbCommand: this project cannot see SqlDataReader's interfaces
            command.CommandTimeout = 5;
            command.CommandText = "SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED; " +
                $"SELECT TOP (20) v, COUNT_BIG(*) FROM (SELECT TOP (5000) {SqlIdentifier.Bracket(column)} AS v " +
                $"FROM {string.Join(".", parts.Select(SqlIdentifier.Bracket))}) s GROUP BY v ORDER BY COUNT_BIG(*) DESC";
            using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            var values = new List<SampleValue>();
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                values.Add(new SampleValue(Spelled(reader.GetValue(0)), reader.GetInt64(1)));
            }

            return values;
        }
        finally
        {
            await TaskScheduler.Default;
        }
    }

    public async Task<CodeSearchOutcome> SearchCodeAsync(string windowId, SearchQuery query, CancellationToken ct)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
        try
        {
            var window = Window(windowId) ?? throw new InvalidOperationException(NoWindow);
            var snapshot = Snapshot(window) ?? throw new InvalidOperationException(NotConnected);
            await TaskScheduler.Default;

            var index = CodeIndexStore.For(snapshot);
            await Task.WhenAny(index.RefreshAsync(null, force: false, ct), Task.Delay(CatalogWait, ct)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            // "Nothing uses it" must not come from a server not looked at yet.
            if (index.Databases.Count == 0) throw new InvalidOperationException("The server's databases are still being read. Try again in a moment.");
            var unread = index.Databases.Where(d => index.Get(d) is null).ToList();
            if (index.Get(ServerIndex.JobsKey) is null || !UserSettings.Current.SqlSearchIncludeJobs) unread.Add("SQL Agent jobs");
            return new CodeSearchOutcome(index.Find(query, snapshot.Database, ct), unread);
        }
        finally
        {
            await TaskScheduler.Default;
        }
    }

    public async Task<string?> InsightsSummaryAsync(string windowId)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        try
        {
            if (Window(windowId) is not { } window) return null;
            if (RunWatcher.IsRunning(window.Editor)) return "The query is still running";
            if (LastResult(window.Editor, Messages(window.Editor)) is null) return null;

            var cost = RunWatcher.LastCost(window.Editor);
            var planXml = GridInternals.FindEditorType(window.Editor.GetType()) is { } type ? InsightsInternals.For(type)?.PlanXml(window.Editor) : null;
            await TaskScheduler.Default;

            // The first line holds no data values (see IAssistantHost.InsightsSummaryAsync); findings may.
            var lines = new List<string> { cost is null ? "The last run's cost was not measured (Query Insights' run cost is off)." : "Last run: " + cost.Summary(CultureInfo.InvariantCulture) };
            if (planXml is null)
            {
                lines.Add("No execution plan: run with Include Actual Execution Plan (Ctrl+M) for plan findings.");
                return string.Join("\n", lines);
            }

            try
            {
                var plan = PlanAnalyzer.Analyze(planXml, CultureInfo.InvariantCulture);
                lines.Add(plan.Findings.Count == 0 ? "The plan has no findings." : $"Findings of the {(plan.IsActual ? "actual" : "estimated")} plan, most costly first:");
                lines.AddRange(plan.Findings.Select(f =>
                    $"- {(plan.Statements.Count > 1 ? $"Query {f.Statement}: " : "")}{f.Title}: {f.Advice}{(f.Fix is null ? "" : " Fix: " + f.Fix)}"));
            }
            catch (FormatException ex)
            {
                lines.Add("The execution plan could not be read: " + ex.Message);
            }

            return string.Join("\n", lines);
        }
        finally
        {
            await TaskScheduler.Default;
        }
    }

    public async Task<ResultRows?> ReadResultsAsync(string windowId, int maxRows)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        try
        {
            if (Window(windowId) is not { } window || RunWatcher.IsRunning(window.Editor) || ResultsGridIntegration.Internals is not { } internals ||
                Grids(window.Editor, internals).FirstOrDefault() is not { } grid)
            {
                return null;
            }

            return new ResultRows(grid.ReadHeader(internals).Columns, grid.Rows(internals).Take(maxRows).Select(row => (IReadOnlyList<string?>)row).ToList());
        }
        finally
        {
            await TaskScheduler.Default;
        }
    }

    /// <summary>The window's id: a counter the window keeps for the session. Its view is remembered for <see cref="Window"/>.</summary>
    private static string IdOf(object editor, IWpfTextView view)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var id = s_ids.GetValue(editor, key =>
        {
            foreach (var closed in s_views.Where(p => !p.Value.TryGetTarget(out var v) || v.IsClosed).Select(p => p.Key).ToList()) s_views.Remove(closed);
            return "w" + ++s_lastId;
        });
        s_views[id] = new WeakReference<IWpfTextView>(view);
        return id;
    }

    /// <summary>
    /// The editor of window <paramref name="windowId"/> and its buffer's version right after the assistant wrote
    /// <paramref name="sql"/> there, if that was the assistant's last write in it; null otherwise or once it is closed.
    /// </summary>
    internal static (IWpfTextView View, int Version)? LastWrite(string windowId, string sql)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return s_writes.TryGetValue(windowId, out var write) && write.Sql == sql && Window(windowId) is { View: var view } ? (view, write.Version) : null;
    }

    /// <summary>The query window <paramref name="windowId"/> names; null once it is closed.</summary>
    private static QueryWindow? Window(string windowId)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return s_views.TryGetValue(windowId, out var weak) && weak.TryGetTarget(out var view) && !view.IsClosed ? Open(view) : null;
    }

    private static QueryWindow? Open(IWpfTextView view)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return QueryWindows.FrameOf(view) is { } frame && QueryWindows.Window(frame) is { } editor ? new QueryWindow(view, frame, editor) : null;
    }

    /// <summary>The window's connection for connections of Didyma's own; null when it is not connected (or signs in interactively).</summary>
    private static ConnectionSnapshot? Snapshot(QueryWindow window)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return QueryWindows.Connection(window.Editor) is { } info ? ActiveConnection.Capture(info) : null;
    }

    /// <summary>The window's Messages text; null when it cannot be read.</summary>
    private static string? Messages(object editor)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return GridInternals.FindEditorType(editor.GetType()) is { } type ? InsightsInternals.For(type)?.Messages(editor) : null;
    }

    /// <summary>SSMS's result for the window's last run: "" when it ran before the assistant followed runs (its Messages tell), null when it has not run.</summary>
    private static string? LastResult(object editor, string? messages) =>
        s_results.TryGetValue(editor, out var seen) ? seen.Value.Result : string.IsNullOrWhiteSpace(messages) ? null : "";

    private static void Remember(object editor, string result, bool byAssistant) =>
        s_results.GetValue(editor, key => new StrongBox<(string, bool)>(("", false))).Value = (result, byAssistant);

    /// <summary>What the window's last run left: SSMS's result for it (see <see cref="LastResult"/>), its Messages text and each results grid's shape.</summary>
    private static (string? Result, string? Messages, List<ResultShape> Shapes) ReadRun(object editor)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var messages = Messages(editor);
        var shapes = ResultsGridIntegration.Internals is { } internals
            ? Grids(editor, internals).Select(grid => new ResultShape(grid.RowCount, grid.ReadHeader(internals).Columns)).ToList()
            : new List<ResultShape>();
        return (LastResult(editor, messages), messages, shapes);
    }

    /// <summary>The window's results grids, whole, top to bottom as the Results tab shows them.</summary>
    private static List<GridSelection> Grids(object editor, GridInternals internals)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return internals.TabHost.GetValue(editor) is Control host
            ? ResultsGridIntegration.Grids(host).OrderBy(g => host.PointToClient(g.PointToScreen(Point.Empty)).Y).Select(g => GridSelection.Whole(g, internals)!).ToList()
            : new List<GridSelection>();
    }

    private static RunOutcome Failed(string message) => new(false, null, null, message, Array.Empty<ResultShape>());

    /// <summary>A sampled value as a filter on it would spell it; null for NULL.</summary>
    private static string? Spelled(object value) => value switch
    {
        DBNull => null,
        byte[] bytes => "0x" + BitConverter.ToString(bytes).Replace("-", ""),
        DateTime date => date.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
        DateTimeOffset date => date.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF zzz", CultureInfo.InvariantCulture),
        bool flag => flag ? "1" : "0",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture),
    };
}
