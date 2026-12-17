using System;
using System.IO;
using System.Runtime.CompilerServices;
using EnvDTE;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Didyma.Core.History;
using Task = System.Threading.Tasks.Task;
using TaskContinuationOptions = System.Threading.Tasks.TaskContinuationOptions;
using TaskScheduler = System.Threading.Tasks.TaskScheduler;

namespace Didyma.Ssms.History;

/// <summary>
/// Records every query SSMS runs: it listens to the Query.Execute command (F5, Ctrl+E, the
/// Execute button) and keeps what will run — the selection, or else the whole window — with
/// the server, database and login of the window. Stored in %APPDATA%\Didyma\history.tsv.
/// </summary>
internal static class HistoryRecorder
{
    public static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Didyma", "history.tsv");

    private static readonly Lazy<QueryHistory> Store = new(() => new QueryHistory(FilePath, TimeSpan.FromDays(Options.UserSettings.Current.HistoryDays), 50_000));

    // DTE drops its event sources unless someone holds them.
    private static CommandEvents? s_executeEvents;

    /// <summary>The entry of the run each query window has going, until its result arrives.</summary>
    private static readonly ConditionalWeakTable<object, string> s_running = new();

    /// <summary>The entry of each query window's last finished run, until its cost arrives.</summary>
    private static readonly ConditionalWeakTable<object, string> s_finished = new();

    public static QueryHistory History => Store.Value;

    public static void Start(DTE dte)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var execute = dte.Commands.Item("Query.Execute");
        s_executeEvents = dte.Events.CommandEvents[execute.Guid, execute.ID];
        // A run the execution warning cancelled never happened.
        s_executeEvents.BeforeExecute += (string guid, int id, object customIn, object customOut, ref bool cancel) =>
        {
            if (!cancel) Record(dte);
        };
        Execution.RunWatcher.Completed += OnCompleted;
        Execution.RunWatcher.Measured += OnMeasured;
        Log.Info("Query history is recording.");
    }

    /// <summary>The run's status and duration go onto its entry.</summary>
    private static void OnCompleted(object editor, TimeSpan elapsed, string result)
    {
        if (!s_running.TryGetValue(editor, out var id)) return;
        s_running.Remove(editor);
        s_finished.Remove(editor);
        s_finished.Add(editor, id);
        Write(() => History.Complete(id, HistoryEntry.StatusOf(result), elapsed), "A query's result could not be added to the history.");
    }

    /// <summary>The run's CPU and logical reads go onto its entry, when Query Insights could read them.</summary>
    private static void OnMeasured(object editor, Didyma.Core.Insights.RunCost cost)
    {
        if (!s_finished.TryGetValue(editor, out var id)) return;
        s_finished.Remove(editor);
        if (cost is { CpuMs: { } cpu, LogicalReads: { } reads }) Write(() => History.RecordCost(id, cpu, reads), "A query's cost could not be added to the history.");
    }

    private static readonly object WriteGate = new();
    private static Task s_writes = Task.CompletedTask;

    /// <summary>Off the UI thread and one after another, so a quick run's result never overtakes its own entry.</summary>
    private static void Write(Action write, string failure)
    {
        lock (WriteGate)
        {
            s_writes = s_writes.ContinueWith(_ =>
            {
                try
                {
                    write();
                }
                catch (Exception ex)
                {
                    Log.Error(failure, ex);
                }
            }, System.Threading.CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    /// <summary>The query window SSMS is about to run (its document view), or null.</summary>
    internal static object? ActiveEditor()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return Package.GetGlobalService(typeof(SVsShellMonitorSelection)) is IVsMonitorSelection selection &&
               ErrorHandler.Succeeded(selection.GetCurrentElementValue((uint)VSConstants.VSSELELEMID.SEID_DocumentFrame, out var value)) &&
               value is IVsWindowFrame frame &&
               ErrorHandler.Succeeded(frame.GetProperty((int)__VSFPROPID.VSFPROPID_DocView, out var editor))
            ? editor
            : null;
    }

    /// <summary>What Query.Execute is about to run: the selection, or else the whole window; null when blank.</summary>
    internal static string? ExecutedText(DTE dte)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (dte.ActiveDocument?.Object("TextDocument") is not TextDocument document) return null;
        var selection = (document.Selection as TextSelection)?.Text;
        var text = string.IsNullOrWhiteSpace(selection)
            ? document.StartPoint.CreateEditPoint().GetText(document.EndPoint)
            : selection!;
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static void Record(DTE dte)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            if (!Options.UserSettings.Current.RecordHistory) return;
            if (ExecutedText(dte) is not { } text) return;

            var window = ActiveConnection.Describe();
            var entry = new HistoryEntry(DateTime.UtcNow, window?.Server ?? "", window?.Database ?? "", window?.Login ?? "", text.Trim(),
                Guid.NewGuid().ToString("N").Substring(0, 12), Source: dte.ActiveDocument?.Name ?? "");
            if (ActiveEditor() is { } editor)
            {
                s_running.Remove(editor);
                s_running.Add(editor, entry.Id);
            }

            // The file write leaves the UI thread; F5 must not wait on the disk.
            Write(() => History.Add(entry), "A query could not be added to the history.");
        }
        catch (Exception ex)
        {
            Log.Error("A query could not be recorded.", ex);
        }
    }
}
