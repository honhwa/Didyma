using System;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.Management.Common;
using Microsoft.SqlServer.Management.Smo.RegSvrEnum;
using Microsoft.SqlServer.Management.UI.ConnectionDlg;
using Microsoft.SqlServer.Management.UI.VSIntegration;
using Microsoft.VisualStudio.Shell;

namespace Didyma.Ssms;

/// <param name="Key">Identifies the server and login, so two logins never share a catalog.</param>
/// <param name="ConnectionString">For new connections of our own; the query window's session is never used.</param>
/// <param name="Database">The database the query window is set to, if any.</param>
internal sealed record ConnectionSnapshot(string Key, string ServerName, string ConnectionString, string? Database);

/// <summary>
/// Reads the active query window's connection through SSMS internals (ServiceCache in
/// SqlPackageBase). Undocumented and unsupported, so "not available" is a normal answer.
/// </summary>
internal static class ActiveConnection
{
    private static bool s_reported;

    /// <summary>Server, database and login of the active query window, for the history. Opens nothing.</summary>
    public static (string Server, string Database, string Login)? Describe()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            var info = ServiceCache.ScriptFactory?.CurrentlyActiveWndConnectionInfo?.UIConnectionInfo;
            return info is null || string.IsNullOrEmpty(info.ServerName)
                ? null
                : (info.ServerName, UIConnectionInfoUtil.GetDatabaseName(info) ?? "", info.UserName ?? "");
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Must be called on the UI thread. Null when there is no connected query window.</summary>
    public static ConnectionSnapshot? Capture()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return Capture(() => ServiceCache.ScriptFactory?.CurrentlyActiveWndConnectionInfo?.UIConnectionInfo);
    }

    /// <summary>Like <see cref="Capture()"/>, for the window whose connection is <paramref name="info"/>.</summary>
    public static ConnectionSnapshot? Capture(UIConnectionInfo info)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return Capture(() => info);
    }

    private static ConnectionSnapshot? Capture(Func<UIConnectionInfo?> read)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            var info = read();
            if (info is null || string.IsNullOrEmpty(info.ServerName) ||
                UIConnectionInfoUtil.GetCoreConnectionInfo(info) is not SqlConnectionInfo core)
            {
                return null;
            }

            var copy = (SqlConnectionInfo)core.Copy();
            copy.ApplicationName = PackageIds.DisplayName;
            using var connection = (DbConnection)copy.CreateConnectionObject();

            // Our background connections must never pop a sign-in window: interactive Entra
            // sign-ins are left out until the token SSMS already holds can be reused.
            var authentication = new SqlConnectionStringBuilder(connection.ConnectionString).Authentication;
            if (authentication is SqlAuthenticationMethod.ActiveDirectoryInteractive or SqlAuthenticationMethod.ActiveDirectoryDeviceCodeFlow)
            {
                Report($"Completion is off for {info.ServerName}: interactive Entra sign-in is not supported yet.");
                return null;
            }

            var database = UIConnectionInfoUtil.GetDatabaseName(info);
            return new ConnectionSnapshot(
                $"{info.ServerName}|{info.UserName}|{info.AuthenticationType}".ToUpperInvariant(),
                info.ServerName,
                connection.ConnectionString,
                string.IsNullOrEmpty(database) ? null : database);
        }
        catch (Exception ex)
        {
            if (!s_reported)
            {
                s_reported = true;
                Log.Error("Could not read the query window's connection; completion is off for it.", ex);
            }

            return null;
        }
    }

    private static readonly System.Collections.Generic.HashSet<string> s_reportedMessages = new();

    /// <summary>Logs a message once per session; Capture runs on every keystroke that opens a list.</summary>
    private static void Report(string message)
    {
        if (s_reportedMessages.Add(message))
        {
            Log.Info(message);
        }
    }
}
