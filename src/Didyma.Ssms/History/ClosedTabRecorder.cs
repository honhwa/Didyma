using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Didyma.Core.History;
using EnvDTE;
using Microsoft.SqlServer.Management.Smo.RegSvrEnum;
using Microsoft.SqlServer.Management.UI.VSIntegration;
using Microsoft.SqlServer.Management.UI.VSIntegration.Editors;
using Microsoft.VisualStudio.Shell;

namespace Didyma.Ssms.History;

/// <summary>
/// Remembers the query windows that close (text, saved file if any, server and database) in
/// %APPDATA%\Didyma\closed-tabs.tsv, and reopens them. Within the session a window reopens on
/// the connection it had, through SSMS's script factory; after a restart, on the current
/// connection, since no credentials are ever written down.
/// </summary>
internal static class ClosedTabRecorder
{
    public static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Didyma", "closed-tabs.tsv");

    private const int Capacity = 20;

    // shortcut: windows over 1M characters are not remembered, to keep closing fast and the file small; raise it if they are missed.
    private const int MaxText = 1_000_000;

    private static readonly Lazy<ClosedTabs> Store = new(() => new ClosedTabs(FilePath, Capacity));

    // In memory only: the connection each window closed with, to reopen it connected.
    private static readonly Dictionary<ClosedTab, UIConnectionInfo> s_connections = new();

    // DTE drops its event sources unless someone holds them.
    private static DocumentEvents? s_events;

    public static IReadOnlyList<ClosedTab> Items => Store.Value.Items;

    public static void Start(DTE dte)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        s_events = dte.Events.DocumentEvents[null];
        s_events.DocumentClosing += Record;
    }

    private static void Record(Document document)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            var path = document.FullName;
            if (!VsShellUtilities.IsDocumentOpen(ServiceProvider.GlobalProvider, path, Guid.Empty, out _, out _, out var frame) ||
                frame is null || QueryWindows.Window(frame) is not { } window ||
                document.Object("TextDocument") is not TextDocument textDocument)
            {
                return;
            }

            var text = textDocument.StartPoint.CreateEditPoint().GetText(textDocument.EndPoint);
            if (string.IsNullOrWhiteSpace(text) || text.Length > MaxText) return;

            var info = QueryWindows.Connection(window);
            // A new query lives in a temporary file (or none); only a file the user saved is reopened by path.
            var saved = File.Exists(path) && !path.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase) ? path : "";
            var tab = new ClosedTab(DateTime.UtcNow, saved, info?.ServerName ?? "", info is null ? "" : QueryWindows.Database(info), text);
            Store.Value.Add(tab);
            if (info is not null) s_connections[tab] = info.Copy();
            foreach (var gone in s_connections.Keys.Except(Store.Value.Items).ToList()) s_connections.Remove(gone);
        }
        catch (Exception ex)
        {
            Log.Error("A closed query window could not be remembered.", ex);
        }
    }

    /// <summary>Reopens <paramref name="tab"/>, or the window closed last.</summary>
    public static void Reopen(ClosedTab? tab = null)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            tab ??= Store.Value.Items.FirstOrDefault();
            if (tab is null)
            {
                Log.Info("There is no closed query window to reopen.");
                return;
            }

            s_connections.TryGetValue(tab, out var info);
            var factory = ServiceCache.ScriptFactory;
            if (tab.FilePath.Length > 0 && File.Exists(tab.FilePath))
            {
                if (info is not null) factory.CreateNewScript(tab.FilePath, info.Copy(), null);
                else VsShellUtilities.OpenDocument(ServiceProvider.GlobalProvider, tab.FilePath);
            }
            else
            {
                if (info is not null) factory.CreateNewBlankScript(ScriptType.Sql, info.Copy(), null);
                else factory.CreateNewBlankScript(ScriptType.Sql);
                if (Package.GetGlobalService(typeof(DTE)) is DTE dte && dte.ActiveDocument?.Selection is TextSelection selection)
                {
                    selection.Insert(tab.Text, (int)vsInsertFlags.vsInsertFlagsInsertAtStart);
                }
            }

            Store.Value.Take(tab);
            s_connections.Remove(tab);
        }
        catch (Exception ex)
        {
            Log.Error("The closed query window could not be reopened.", ex);
        }
    }
}
