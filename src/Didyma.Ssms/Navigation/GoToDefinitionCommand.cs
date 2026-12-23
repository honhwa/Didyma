using System;
using System.Linq;
using System.Threading.Tasks;
using EnvDTE;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.Management.Smo.RegSvrEnum;
using Microsoft.SqlServer.Management.UI.ConnectionDlg;
using Microsoft.SqlServer.Management.UI.VSIntegration;
using Microsoft.SqlServer.Management.UI.VSIntegration.Editors;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Threading;
using Didyma.Core.Catalog;
using Didyma.Core.Completion;
using Didyma.Core.Navigation;
using Didyma.Core.Scripting;
using Didyma.Ssms.Catalog;
using Task = System.Threading.Tasks.Task;

namespace Didyma.Ssms.Navigation;

/// <summary>
/// F12, Go to Definition: a variable, alias, #temp table, table variable or CTE jumps to where the
/// script declares it; a view, procedure or function opens its definition as ALTER in a new query
/// window, and a table opens a CREATE TABLE written from the catalog.
/// </summary>
internal static class GoToDefinitionCommand
{
    public static void Run(JoinableTaskFactory jtf)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (Pocket.EditorTracker.LastFocused is not { } view)
        {
            Status("Open a query window first.");
            return;
        }

        var connection = ActiveConnection.Capture();
        ICatalogSource catalog = connection is null ? EmptyCatalog.Instance : CatalogStore.For(connection);
        var caret = view.Caret.Position.BufferPosition;
        switch (Definitions.Find(caret.Snapshot.GetText(), caret.Position, catalog, connection?.Database))
        {
            case ScriptDefinition script:
                var span = new SnapshotSpan(caret.Snapshot, script.Position, Math.Min(script.Length, caret.Snapshot.Length - script.Position));
                view.Selection.Select(span, isReversed: false);
                view.Caret.MoveTo(span.Start);
                view.ViewScroller.EnsureSpanVisible(span, EnsureSpanVisibleOptions.AlwaysCenter);
                break;
            case ServerDefinition { Object: { Kind: ObjectKind.Table } table, Database: var database }:
                Open(database, TableScript.Create(table, database is null ? Array.Empty<ForeignKey>() : catalog.GetDatabase(database)?.ForeignKeys ?? Array.Empty<ForeignKey>()));
                break;
            case ServerDefinition { Object: { Kind: ObjectKind.Synonym } synonym }:
                Status($"{synonym.Schema}.{synonym.Name} is a synonym; its target is listed in sys.synonyms.");
                break;
            case ServerDefinition server when connection is not null:
                _ = jtf.RunAsync(() => ScriptModuleAsync(jtf, connection.ConnectionString, server));
                break;
            default:
                Status("No definition found for the name at the caret.");
                break;
        }
    }

    /// <summary>Reads a view's, procedure's or function's text from the server on a short connection of our own, then opens it as ALTER.</summary>
    private static async Task ScriptModuleAsync(JoinableTaskFactory jtf, string connectionString, ServerDefinition server)
    {
        try
        {
            var definition = await ReadAsync(connectionString, server);
            await jtf.SwitchToMainThreadAsync();
            if (definition is null) return;

            Open(server.Database, Definitions.AsAlter(definition));
        }
        catch (Exception ex)
        {
            Log.Error("The definition could not be read.", ex);
        }
    }

    /// <summary>A module's text, read off the UI thread on a short connection of our own; null, said on the status bar, when it is hidden.</summary>
    internal static async Task<string?> ReadAsync(string connectionString, ServerDefinition server)
    {
        await TaskScheduler.Default;
        string? definition;
        var builder = new SqlConnectionStringBuilder(connectionString) { InitialCatalog = server.Database ?? "" };
        using (var connection = new SqlConnection(builder.ConnectionString))
        {
            await connection.OpenAsync().ConfigureAwait(false);
            using var command = new SqlCommand("SELECT OBJECT_DEFINITION(OBJECT_ID(@name))", connection) { CommandTimeout = 15 };
            command.Parameters.AddWithValue("@name", $"{SqlIdentifier.Quote(server.Object.Schema)}.{SqlIdentifier.Quote(server.Object.Name)}");
            definition = await command.ExecuteScalarAsync().ConfigureAwait(false) as string;
        }

        if (definition is null)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            Status($"The definition of {server.Object.Schema}.{server.Object.Name} cannot be read: it is encrypted, or this login may not see it.");
        }
        return definition;
    }

    /// <summary>
    /// A new query window set to the object's database, holding <paramref name="script"/>, with the caret on its
    /// <paramref name="line"/>; on <paramref name="connection"/>, or else on the active window's.
    /// </summary>
    internal static void Open(string? database, string script, UIConnectionInfo? connection = null, int line = 1)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            var factory = ServiceCache.ScriptFactory;
            var info = connection ?? factory.CurrentlyActiveWndConnectionInfo?.UIConnectionInfo;
            if (info is null) factory.CreateNewBlankScript(ScriptType.Sql);
            else
            {
                info = info.Copy();
                if (database is not null) UIConnectionInfoUtil.SetDatabaseName(info, database);
                factory.CreateNewBlankScript(ScriptType.Sql, info, null);
            }

            var header = database is null ? "" : $"USE {SqlIdentifier.Quote(database)};\r\nGO\r\n\r\n";
            var text = header + script.Replace("\r\n", "\n").Replace("\n", "\r\n");
            if (Package.GetGlobalService(typeof(DTE)) is DTE dte && dte.ActiveDocument?.Selection is TextSelection selection)
            {
                selection.Insert(text, (int)vsInsertFlags.vsInsertFlagsInsertAtStart);
                selection.StartOfDocument();
                if (line > 1)
                {
                    selection.GotoLine(line + header.Count(c => c == '\n'));
                    selection.ActivePoint.TryToShow(vsPaneShowHow.vsPaneShowCentered);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("A new query window could not be opened.", ex);
        }
    }

    internal static void Status(string text)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (Package.GetGlobalService(typeof(SVsStatusbar)) is IVsStatusbar bar) bar.SetText("Didyma: " + text);
        Log.Info(text);
    }
}
