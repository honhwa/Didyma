using System;
using System.IO;
using EnvDTE;
using Microsoft.VisualStudio.Shell;
using Didyma.Core.History;
using Task = System.Threading.Tasks.Task;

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
        Log.Info("Query history is recording.");
    }

    private static void Record(DTE dte)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            if (!Options.UserSettings.Current.RecordHistory) return;
            if (dte.ActiveDocument?.Object("TextDocument") is not TextDocument document) return;
            var selection = (document.Selection as TextSelection)?.Text;
            var text = string.IsNullOrWhiteSpace(selection)
                ? document.StartPoint.CreateEditPoint().GetText(document.EndPoint)
                : selection!;
            if (string.IsNullOrWhiteSpace(text)) return;

            var window = ActiveConnection.Describe();
            var entry = new HistoryEntry(DateTime.UtcNow, window?.Server ?? "", window?.Database ?? "", window?.Login ?? "", text.Trim());

            // The file write leaves the UI thread; F5 must not wait on the disk.
            _ = Task.Run(() =>
            {
                try
                {
                    History.Add(entry);
                }
                catch (Exception ex)
                {
                    Log.Error("A query could not be added to the history.", ex);
                }
            });
        }
        catch (Exception ex)
        {
            Log.Error("A query could not be recorded.", ex);
        }
    }
}
