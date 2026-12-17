using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Didyma.Core.Insights;
using Didyma.Ssms.Options;
using EnvDTE;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.Management.UI.VSIntegration;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace Didyma.Ssms.Execution;

/// <summary>
/// Follows each query window's runs. A window is picked up when Query.Execute is about to run in
/// it; from then on SSMS's own start and end events (see <see cref="RunInternals"/>) are used, so
/// every later run counts however it was started. After a run it tells about a long run that
/// finished while SSMS was in the background (<see cref="LongRunNotifier"/>) and reads the
/// window's session once: its open transactions, which the environment bar shows, and its
/// counters, whose difference from the reading before is what the run cost (Query Insights).
/// The session is read on a short connection of Didyma's own when the login may see other
/// sessions (VIEW SERVER STATE), or else on the window's own connection between runs.
/// </summary>
internal static class RunWatcher
{
    /// <summary>Why a run has no CPU or reads when it is the first one seen in its window.</summary>
    private const string FirstRunNote = "CPU and reads from this window's next run on";

    private sealed class Window
    {
        public DateTime? StartedUtc;

        /// <summary>When Query.Execute was about to run here: a run may start at any moment until <see cref="StartedUtc"/> says it did.</summary>
        public DateTime? StartingUtc;

        public int? OpenTransactions;
        public int Runs;

        /// <summary>The session after the last run (or before the first): where the next run's cost starts from.</summary>
        public SessionReading? Baseline;

        public RunCost? Cost;

        /// <summary>One read of the window's own connection at a time, and never while a run starts.</summary>
        public readonly SemaphoreSlim Gate = new(1, 1);
    }

    private static readonly ConditionalWeakTable<object, Window> s_windows = new();
    private static readonly HashSet<string> s_reported = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>By server and login: whether Didyma's own connection can see other sessions.</summary>
    private static readonly ConcurrentDictionary<string, bool> s_seesOthers = new(StringComparer.Ordinal);

    private static RunInternals? s_internals;
    private static bool s_off;

    // DTE drops its event sources unless someone holds them.
    private static CommandEvents[] s_executeEvents = Array.Empty<CommandEvents>();

    public static void Start(DTE dte)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var execute = dte.Commands.Item("Query.Execute");
        // Query.Parse (2) and Display Estimated Execution Plan (11) of the same command set use the window's connection too.
        var ids = new[] { execute.ID, 2, 11 };
        s_executeEvents = new CommandEvents[ids.Length];
        for (var i = 0; i < ids.Length; i++)
        {
            s_executeEvents[i] = dte.Events.CommandEvents[execute.Guid, ids[i]];
            s_executeEvents[i].BeforeExecute += (string guid, int id, object customIn, object customOut, ref bool cancel) =>
            {
                if (!cancel) Watch();
            };
        }
    }

    /// <summary>A run ended in a query window (its SqlScriptEditorControl): how long it took and SSMS's result. Raised on the UI thread.</summary>
    public static event Action<object, TimeSpan, string>? Completed;

    /// <summary>A run's cost was read, shortly after <see cref="Completed"/>. Raised on the UI thread.</summary>
    public static event Action<object, RunCost>? Measured;

    /// <summary>How many transactions <paramref name="window"/>'s session left open in its last run; null for none or unknown.</summary>
    public static int? OpenTransactions(object window) => s_windows.TryGetValue(window, out var state) ? state.OpenTransactions : null;

    /// <summary>What the last run of <paramref name="window"/> cost; null before its first run.</summary>
    public static RunCost? LastCost(object window) => s_windows.TryGetValue(window, out var state) ? state.Cost : null;

    /// <summary>The window's session as last read; null when it has not been.</summary>
    public static SessionReading? LastReading(object window) => s_windows.TryGetValue(window, out var state) ? state.Baseline : null;

    /// <summary>Whether a run is going on in <paramref name="window"/>.</summary>
    // shortcut: a window is followed from its first Query.Execute on, so a run started otherwise before that is not seen; read SSMS's own executing flag if that bites.
    public static bool IsRunning(object window) => s_windows.TryGetValue(window, out var state) && state.StartedUtc is not null;

    /// <summary>The query window's own open connection, its session; null when it has none or this SSMS hides it.</summary>
    public static SqlConnection? Connection(object window)
    {
        if (s_internals is null && !s_off && ResultsGrid.GridInternals.FindEditorType(window.GetType()) is { } editorType)
        {
            s_internals = RunInternals.Resolve(editorType);
            s_off = s_internals is null;
        }

        return s_internals?.Connection(window);
    }

    /// <summary>Picks up the active query window, which is the one about to run.</summary>
    private static void Watch()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            if (s_off || Package.GetGlobalService(typeof(SVsShellMonitorSelection)) is not IVsMonitorSelection selection ||
                ErrorHandler.Failed(selection.GetCurrentElementValue((uint)VSConstants.VSSELELEMID.SEID_DocumentFrame, out var value)) ||
                value is not IVsWindowFrame frame ||
                ErrorHandler.Failed(frame.GetProperty((int)__VSFPROPID.VSFPROPID_DocView, out var editor)) || editor is null ||
                ResultsGrid.GridInternals.FindEditorType(editor.GetType()) is not { } editorType)
            {
                return;
            }

            if (!s_windows.TryGetValue(editor, out var state))
            {
                s_internals ??= RunInternals.Resolve(editorType);
                if (s_internals is null)
                {
                    s_off = true;
                    return;
                }

                state = s_windows.GetValue(editor, _ => new Window());
                s_internals.Subscribe(editor, () =>
                {
                    state.StartedUtc = DateTime.UtcNow;
                    state.StartingUtc = null;
                }, result => OnCompleted(editor, frame, state, result));
            }

            Starting(editor, state);
        }
        catch (Exception ex)
        {
            s_off = true;
            Log.Error("Run notices failed and are off.", ex);
        }
    }

    /// <summary>
    /// A run is about to start in the window: no read of its connection may overlap it, so this
    /// waits out one still going (it takes milliseconds); and the window's first run gets its
    /// starting point from Didyma's own connection, when the login may see the window's session.
    /// </summary>
    private static void Starting(object editor, Window state)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (state.Gate.Wait(TimeSpan.FromSeconds(3)))
        {
            state.StartingUtc = DateTime.UtcNow;
            state.Gate.Release();
        }

        if (state.Baseline is not null || !UserSettings.Current.InsightsRunCost || Target(editor) is not { Snapshot: { } snapshot } target ||
            (s_seesOthers.TryGetValue(snapshot.Key, out var sees) && !sees))
        {
            return;
        }

        // shortcut: a script whose first batch ends before this read lands counts from there on; reading inside SSMS's own run would be exact.
        var runs = state.Runs;
        _ = Task.Run(async () =>
        {
            var reading = await ReadOwnAsync(snapshot, target.Session).ConfigureAwait(false);
            if (reading is not null && state.Runs == runs && state.Baseline is null) state.Baseline = reading;
        });
    }

    private static void OnCompleted(object editor, IVsWindowFrame frame, Window state, string result)
    {
        // No start seen (SSMS did not raise it): no duration rather than one measured from an older run.
        var elapsed = state.StartedUtc is { } started ? DateTime.UtcNow - started : TimeSpan.Zero;
        state.StartedUtc = null;
#pragma warning disable VSSDK007 // fire and forget: the notices are best effort
        _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
#pragma warning restore VSSDK007
        {
            try
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                Completed?.Invoke(editor, elapsed, result);
                LongRunNotifier.OnFinished(frame, elapsed, result);
                var run = ++state.Runs;
                state.OpenTransactions = null;
                var settings = UserSettings.Current;
                if (!settings.OpenTransactionNotice && !settings.InsightsRunCost) return;

                var rows = ResultsGrid.GridInternals.FindEditorType(editor.GetType()) is { } editorType ? Insights.InsightsInternals.For(editorType)?.RowsAffected(editor) : null;
                var (reading, note) = Target(editor) is { } target
                    ? await Task.Run(() => ReadSessionAsync(state, target))
                    : (null, "the window is not connected");
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (state.Runs != run) return;

                state.OpenTransactions = reading?.OpenTransactions > 0 ? reading.OpenTransactions : null;
                if (!settings.InsightsRunCost) return;
                var cost = RunCost.Between(state.Baseline, reading, elapsed, rows, note ?? (state.Baseline is null ? FirstRunNote : null));
                // Without a reading the next run has no starting point, rather than one that spans two runs.
                state.Baseline = reading is { IsPartial: false } ? reading : null;
                state.Cost = cost;
                if (settings.InsightsStatusBar && Package.GetGlobalService(typeof(SVsStatusbar)) is IVsStatusbar bar) bar.SetText($"{PackageIds.DisplayName}: {cost.Summary()}");
                Measured?.Invoke(editor, cost);
            }
            catch (Exception ex)
            {
                Log.Error("A finished run could not be checked.", ex);
            }
        });
    }

    /// <summary>The window's live connection, its session id and its connection for new connections of Didyma's own (null for interactive Entra sign-ins).</summary>
    private static (SqlConnection Connection, int Session, ConnectionSnapshot? Snapshot)? Target(object editor)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return editor is ISqlToolsWindowWithConnectionState window && QueryWindows.Connection(window) is { } info && Connection(editor) is { } connection
            ? (connection, connection.ServerProcessId, ActiveConnection.Capture(info))
            : null;
    }

    /// <summary>
    /// The window's session after a run, with why it could not be read: from Didyma's own
    /// connection when the login may see it, else from the window's own connection, unless
    /// another run has started there.
    /// </summary>
    private static async Task<(SessionReading? Reading, string? Note)> ReadSessionAsync(Window state, (SqlConnection Connection, int Session, ConnectionSnapshot? Snapshot) target)
    {
        if (target.Snapshot is { } snapshot && !(s_seesOthers.TryGetValue(snapshot.Key, out var sees) && !sees) &&
            await ReadOwnAsync(snapshot, target.Session).ConfigureAwait(false) is { } own)
        {
            return (own, null);
        }

        if (!await state.Gate.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false)) return (null, "the window was busy");
        try
        {
            if (state.StartedUtc is not null || state.StartingUtc > DateTime.UtcNow.AddSeconds(-5)) return (null, "the next run had started");
            var reading = await SessionReading.ReadAsync(target.Connection, null, 2, CancellationToken.None).ConfigureAwait(false);
            return (reading, reading is { IsPartial: true } ? "no CPU or reads while IMPLICIT_TRANSACTIONS is on" : null);
        }
        catch (Exception ex)
        {
            ReportOnce(target.Snapshot?.ServerName ?? "", $"Query Insights could not read the window's session: {ex.Message}");
            return (null, "the session could not be read");
        }
        finally
        {
            state.Gate.Release();
        }
    }

    /// <summary>Session <paramref name="session"/> from a short connection of Didyma's own; null when the login may not see it.</summary>
    private static async Task<SessionReading?> ReadOwnAsync(ConnectionSnapshot snapshot, int session)
    {
        try
        {
            var builder = new SqlConnectionStringBuilder(snapshot.ConnectionString) { ConnectTimeout = 5 };
            using var connection = new SqlConnection(builder.ConnectionString);
            await connection.OpenAsync().ConfigureAwait(false);
            var reading = await SessionReading.ReadAsync(connection, session, 5, CancellationToken.None).ConfigureAwait(false);
            if (s_seesOthers.TryAdd(snapshot.Key, reading is not null) && reading is null)
            {
                Log.Info($"On {snapshot.ServerName} Didyma reads a window's session on the window's own connection, between runs: seeing it from outside takes VIEW SERVER STATE.");
            }

            return reading;
        }
        catch (Exception ex)
        {
            s_seesOthers[snapshot.Key] = false;
            ReportOnce(snapshot.ServerName, $"Didyma could not read sessions on {snapshot.ServerName} from a connection of its own, so it uses the window's own between runs: {ex.Message}");
            return null;
        }
    }

    private static void ReportOnce(string server, string message)
    {
        lock (s_reported)
        {
            if (!s_reported.Add(server)) return;
        }

        Log.Info(message);
    }
}
