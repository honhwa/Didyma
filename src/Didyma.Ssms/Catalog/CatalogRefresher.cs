using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using EnvDTE;
using Microsoft.VisualStudio.Shell;
using Didyma.Core.Catalog;
using Didyma.Ssms.History;

namespace Didyma.Ssms.Catalog;

/// <summary>
/// After a run that creates, alters, drops or renames tables, views or routines, the databases it
/// touched are read again, so completion knows the new table without a Reload Catalog.
/// </summary>
internal static class CatalogRefresher
{
    private sealed class Pending(ConnectionSnapshot connection, Task<IReadOnlyCollection<string>> databases)
    {
        public ConnectionSnapshot Connection { get; } = connection;
        // Worked out off the UI thread: F5 must not wait on tokenizing a long script.
        public Task<IReadOnlyCollection<string>> Databases { get; } = databases;
    }

    // DTE drops its event sources unless someone holds them.
    private static CommandEvents? s_executeEvents;
    private static readonly ConditionalWeakTable<object, Pending> s_running = new();

    public static void Start(DTE dte)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var execute = dte.Commands.Item("Query.Execute");
        s_executeEvents = dte.Events.CommandEvents[execute.Guid, execute.ID];
        s_executeEvents.BeforeExecute += (string guid, int id, object customIn, object customOut, ref bool cancel) =>
        {
            if (!cancel) Note(dte);
        };
        Execution.RunWatcher.Completed += (editor, _, _) =>
        {
            if (!s_running.TryGetValue(editor, out var pending)) return;
            s_running.Remove(editor);
            _ = pending.Databases.ContinueWith(t => CatalogStore.For(pending.Connection).Refresh(t.Result),
                default, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
        };
    }

    private static void Note(DTE dte)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            if (HistoryRecorder.ActiveEditor() is not { } editor) return;
            s_running.Remove(editor);
            if (HistoryRecorder.ExecutedText(dte) is not { } text || ActiveConnection.Capture() is not { } connection) return;
            s_running.Add(editor, new Pending(connection, Task.Run(() => SchemaChanges.Of(text, connection.Database))));
        }
        catch (Exception ex)
        {
            Log.Error("A run could not be checked for schema changes.", ex);
        }
    }
}
