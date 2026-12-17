using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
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
/// finished while SSMS was in the background (<see cref="LongRunNotifier"/>), and asks the
/// server, on a short connection of its own, whether the window's session still has
/// transactions open; the window's environment bar shows the answer.
/// </summary>
internal static class RunWatcher
{
    private const string OpenTransactionsSql = "SELECT open_transaction_count FROM sys.dm_exec_sessions WHERE session_id = @session;";

    private sealed class Window
    {
        public DateTime? StartedUtc;
        public int? OpenTransactions;
        public int Runs;
    }

    private static readonly ConditionalWeakTable<object, Window> s_windows = new();
    private static readonly HashSet<string> s_reported = new(StringComparer.OrdinalIgnoreCase);
    private static RunInternals? s_internals;
    private static bool s_off;

    // DTE drops its event sources unless someone holds them.
    private static CommandEvents? s_executeEvents;

    public static void Start(DTE dte)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var execute = dte.Commands.Item("Query.Execute");
        s_executeEvents = dte.Events.CommandEvents[execute.Guid, execute.ID];
        s_executeEvents.BeforeExecute += (string guid, int id, object customIn, object customOut, ref bool cancel) =>
        {
            if (!cancel) Watch();
        };
    }

    /// <summary>A run ended in a query window (its SqlScriptEditorControl): how long it took and SSMS's result. Raised on the UI thread.</summary>
    public static event Action<object, TimeSpan, string>? Completed;

    /// <summary>How many transactions <paramref name="window"/>'s session left open in its last run; null for none or unknown.</summary>
    public static int? OpenTransactions(object window) => s_windows.TryGetValue(window, out var state) ? state.OpenTransactions : null;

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
                s_windows.TryGetValue(editor, out _) ||
                ResultsGrid.GridInternals.FindEditorType(editor.GetType()) is not { } editorType)
            {
                return;
            }

            s_internals ??= RunInternals.Resolve(editorType);
            if (s_internals is null)
            {
                s_off = true;
                return;
            }

            var state = s_windows.GetValue(editor, _ => new Window());
            s_internals.Subscribe(editor, () => state.StartedUtc = DateTime.UtcNow, result => OnCompleted(editor, frame, state, result));
        }
        catch (Exception ex)
        {
            s_off = true;
            Log.Error("Run notices failed and are off.", ex);
        }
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
                if (!UserSettings.Current.OpenTransactionNotice ||
                    editor is not ISqlToolsWindowWithConnectionState window || QueryWindows.Connection(window) is not { } info ||
                    s_internals!.SessionId(editor) is not { } session ||
                    ActiveConnection.Capture(info) is not { } connection)
                {
                    return;
                }

                var count = await Task.Run(() => CountOpenTransactionsAsync(connection, session));
                if (state.Runs == run) state.OpenTransactions = count > 0 ? count : null;
            }
            catch (Exception ex)
            {
                Log.Error("A finished run could not be checked.", ex);
            }
        });
    }

    /// <summary>Null when the server does not say: seeing another session needs VIEW SERVER STATE.</summary>
    private static async Task<int?> CountOpenTransactionsAsync(ConnectionSnapshot snapshot, int session)
    {
        try
        {
            var builder = new SqlConnectionStringBuilder(snapshot.ConnectionString) { ConnectTimeout = 5 };
            using var connection = new SqlConnection(builder.ConnectionString);
            await connection.OpenAsync().ConfigureAwait(false);
            using var command = new SqlCommand(OpenTransactionsSql, connection) { CommandTimeout = 5 };
            command.Parameters.AddWithValue("@session", session);
            if (await command.ExecuteScalarAsync().ConfigureAwait(false) is int count) return count;
            ReportOnce(snapshot.ServerName, $"Open transactions are not checked on {snapshot.ServerName}: it takes VIEW SERVER STATE to see the window's session.");
        }
        catch (Exception ex)
        {
            ReportOnce(snapshot.ServerName, $"Open transactions could not be checked on {snapshot.ServerName}: {ex.Message}");
        }

        return null;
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
