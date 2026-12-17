using System;
using System.Globalization;
using System.IO;
using System.Linq;

namespace Didyma.Core.Sessions;

/// <summary>
/// The folder of sessions, one per SSMS run, named by start time so names sort oldest first.
/// Keeps the newest few; a session whose SSMS still runs is never touched.
/// </summary>
public sealed class SessionStore
{
    private readonly string _root;
    private readonly int _keep;

    public SessionStore(string root, int keep)
    {
        _root = root;
        _keep = keep;
    }

    /// <summary>Starts this run's session (locked until it is disposed or the process ends) and drops the oldest ones.</summary>
    public Session Begin(DateTime nowUtc)
    {
        var folder = Path.Combine(_root, nowUtc.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N").Substring(0, 6));
        Directory.CreateDirectory(folder);
        var running = new FileStream(Path.Combine(folder, Session.LockFile), FileMode.Create, FileAccess.ReadWrite, FileShare.None);

        foreach (var old in Folders().Skip(_keep).Where(f => !IsRunning(f)))
        {
            try
            {
                Directory.Delete(old, recursive: true);
            }
            catch (IOException)
            {
                // In use or half gone; the next start tries again.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        return new Session(folder, running);
    }

    /// <summary>The newest other session that has ended and has windows; null when there is none.</summary>
    public Session? Previous(Session current) =>
        Folders().Where(f => !string.Equals(f, current.Folder, StringComparison.OrdinalIgnoreCase) && !IsRunning(f))
            .Select(f => new Session(f))
            .FirstOrDefault(s => s.Windows().Count > 0);

    /// <summary>Newest first.</summary>
    private string[] Folders() =>
        Directory.Exists(_root) ? Directory.GetDirectories(_root).OrderByDescending(Path.GetFileName, StringComparer.Ordinal).ToArray() : Array.Empty<string>();

    /// <summary>Its SSMS holds the lock file until the process ends, crash or not.</summary>
    private static bool IsRunning(string folder)
    {
        var path = Path.Combine(folder, Session.LockFile);
        if (!File.Exists(path)) return false;
        try
        {
            using var probe = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }
}
