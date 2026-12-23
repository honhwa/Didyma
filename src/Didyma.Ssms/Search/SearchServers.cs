using System;
using System.Collections.Generic;
using System.Linq;
using Didyma.Ssms.Catalog;
using Didyma.Ssms.Pocket;
using Microsoft.SqlServer.Management.Common;
using Microsoft.SqlServer.Management.Smo.RegSvrEnum;
using Microsoft.SqlServer.Management.UI.ConnectionDlg;
using Microsoft.SqlServer.Management.UI.VSIntegration.ObjectExplorer;
using Microsoft.VisualStudio.Shell;

namespace Didyma.Ssms.Search;

/// <summary>A server SQL Search can search: the connection of a query window or of Object Explorer, as one login.</summary>
/// <param name="Info">A copy of SSMS's own connection, to open query windows with.</param>
internal sealed record SearchServer(ConnectionSnapshot Connection, UIConnectionInfo Info)
{
    public ServerIndex Index => CodeIndexStore.For(Connection);

    public ServerCatalog Catalog => CatalogStore.For(Connection);
}

/// <summary>The servers this SSMS session has been connected to, each kept after its last window closes.</summary>
internal static class SearchServers
{
    private static readonly List<SearchServer> Known = new();

    /// <summary>Every server seen so far, with the ones of the query windows open now and of Object Explorer's selection.</summary>
    public static IReadOnlyList<SearchServer> All()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        foreach (var (_, window) in QueryWindows.All()) Add(QueryWindows.Connection(window));
        Add(ObjectExplorerConnection(), overKnown: false);
        return Known.ToList();
    }

    /// <summary>The server of the query window that last had focus, else of Object Explorer's selection, else the first known.</summary>
    public static SearchServer? Default()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return OfLastEditor() ?? Add(ObjectExplorerConnection(), overKnown: false) ?? All().FirstOrDefault();
    }

    public static SearchServer? OfLastEditor()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return EditorTracker.LastFocused is { } view && QueryWindows.FrameOf(view) is { } frame && QueryWindows.Window(frame) is { } window
            ? Add(QueryWindows.Connection(window))
            : null;
    }

    /// <param name="overKnown">Replace what is known of the server: its database, or its password, may have changed.</param>
    private static SearchServer? Add(UIConnectionInfo? info, bool overKnown = true)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (info is null || ActiveConnection.Capture(info) is not { } connection) return null;
        var at = Known.FindIndex(s => s.Connection.Key == connection.Key);
        if (at >= 0 && !overKnown) return Known[at];
        var server = new SearchServer(connection, info.Copy());
        if (at < 0) Known.Add(server);
        else Known[at] = server;
        return server;
    }

    /// <summary>The connection of the server selected in Object Explorer, so SQL Search works before any query window is open.</summary>
    private static UIConnectionInfo? ObjectExplorerConnection()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            if (Package.GetGlobalService(typeof(IObjectExplorerService)) is not IObjectExplorerService explorer) return null;
            explorer.GetSelectedNodes(out var count, out var nodes);
            if (count == 0 || nodes[0].Connection is not SqlConnectionInfo connection) return null;
            var info = UIConnectionInfoUtil.GetUIConnectionInfoFromConnectionString(connection.ConnectionString, UIConnectionInfoUtil.GetServerType(ServerType.DatabaseEngine));
            UIConnectionInfoUtil.SetDatabaseName(info, "");
            return info;
        }
        catch (Exception ex)
        {
            Log.Info($"Object Explorer's connection could not be read: {ex.Message}");
            return null;
        }
    }
}
