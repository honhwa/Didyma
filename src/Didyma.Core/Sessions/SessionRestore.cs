using System;
using System.Collections.Generic;
using System.Text;

namespace Didyma.Core.Sessions;

/// <summary>How a saved window comes back: on which connection, and what its text starts with.</summary>
public static class SessionRestore
{
    /// <summary>
    /// The connection to reopen <paramref name="window"/> on: the same server and database first,
    /// then the same server (switched to the database). -1 when none matches or it had no server.
    /// </summary>
    public static int Match(SessionWindow window, IReadOnlyList<(string Server, string Database)> connections)
    {
        if (window.Server.Length == 0) return -1;
        var sameServer = -1;
        for (var i = 0; i < connections.Count; i++)
        {
            if (!string.Equals(connections[i].Server, window.Server, StringComparison.OrdinalIgnoreCase)) continue;
            if (string.Equals(connections[i].Database, window.Database, StringComparison.OrdinalIgnoreCase)) return i;
            if (sameServer < 0) sameServer = i;
        }

        return sameServer;
    }

    /// <summary>
    /// The text the reopened window gets: where it was connected, when it reopens unconnected, and
    /// the file it is an unsaved copy of, as comment lines above the saved text.
    /// </summary>
    public static string Text(SessionWindow window, string text, bool connected)
    {
        var header = new StringBuilder();
        if (!connected && window.Server.Length > 0)
        {
            header.Append("-- ").Append(window.Server);
            if (window.Database.Length > 0) header.Append('/').Append(window.Database);
            header.Append("\r\n");
        }

        if (window.FilePath.Length > 0) header.Append("-- Unsaved edits of ").Append(window.FilePath).Append("\r\n");
        return header + text;
    }
}
