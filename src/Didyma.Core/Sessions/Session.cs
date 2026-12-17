using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Didyma.Core.History;

namespace Didyma.Core.Sessions;

/// <summary>A query window as the autosave last saw it.</summary>
/// <param name="Id">Unique within its session; names the file that keeps the text.</param>
/// <param name="FilePath">The saved file the window shows; "" for a new query.</param>
/// <param name="HasCopy">The session keeps the text: a new query, or a file with unsaved edits. Otherwise the file itself is current.</param>
public sealed record SessionWindow(string Id, string Caption, string FilePath, string Server, string Database, bool HasCopy);

/// <summary>
/// One SSMS run's folder: windows.tsv lists the open query windows, &lt;id&gt;.sql keeps the text of
/// each window that has a copy, "closed" marks a session with nothing left to offer, and
/// running.lock stays locked while its SSMS runs. Every file is replaced whole, so a crash
/// mid-write leaves the previous version.
/// </summary>
public sealed class Session : IDisposable
{
    private const string WindowsFile = "windows.tsv";
    private const string ClosedFile = "closed";
    internal const string LockFile = "running.lock";

    private readonly FileStream? _running;

    internal Session(string folder, FileStream? running = null)
    {
        Folder = folder;
        _running = running;
    }

    public string Folder { get; }

    /// <summary>SSMS closed normally, or the user answered the offer to restore the session.</summary>
    public bool Closed => File.Exists(Path.Combine(Folder, ClosedFile));

    public void MarkClosed() => File.WriteAllText(Path.Combine(Folder, ClosedFile), "");

    /// <summary>The windows as last saved; empty when there are none or the list is unreadable.</summary>
    public IReadOnlyList<SessionWindow> Windows()
    {
        var path = Path.Combine(Folder, WindowsFile);
        return File.Exists(path)
            ? File.ReadAllLines(path, Encoding.UTF8).Select(Parse).Where(w => w is not null).Select(w => w!).ToList()
            : Array.Empty<SessionWindow>();
    }

    /// <summary>The kept text of <paramref name="window"/>; null when it has none.</summary>
    public string? Text(SessionWindow window)
    {
        var path = TextPath(window.Id);
        return window.HasCopy && File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : null;
    }

    public void SaveText(string id, string text) => Replace(TextPath(id), text);

    /// <summary>Replaces the list, and drops the copies of windows that no longer need one.</summary>
    public void SaveWindows(IReadOnlyList<SessionWindow> windows)
    {
        Replace(Path.Combine(Folder, WindowsFile), string.Concat(windows.Select(w => Serialize(w) + "\n")));
        var kept = new HashSet<string>(windows.Where(w => w.HasCopy).Select(w => TextPath(w.Id)), StringComparer.OrdinalIgnoreCase);
        foreach (var copy in Directory.GetFiles(Folder, "*.sql").Where(f => !kept.Contains(f))) File.Delete(copy);
    }

    public void Dispose() => _running?.Dispose();

    private string TextPath(string id) => Path.Combine(Folder, id + ".sql");

    private static void Replace(string path, string text)
    {
        var temp = path + ".tmp";
        File.WriteAllText(temp, text, new UTF8Encoding(false));
        if (File.Exists(path)) File.Replace(temp, path, null);
        else File.Move(temp, path);
    }

    private static string Serialize(SessionWindow w) => string.Join("\t",
        QueryHistory.Escape(w.Id), w.HasCopy ? "1" : "0", QueryHistory.Escape(w.Caption), QueryHistory.Escape(w.FilePath),
        QueryHistory.Escape(w.Server), QueryHistory.Escape(w.Database));

    /// <summary>Null for a line that is not a window (a torn line, a hand edit, an id that is not a plain file name).</summary>
    private static SessionWindow? Parse(string line)
    {
        var parts = line.Split('\t');
        if (parts.Length != 6 || parts[1] is not ("0" or "1")) return null;
        var id = QueryHistory.Unescape(parts[0]);
        if (id.Length == 0 || id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || id.StartsWith(".", StringComparison.Ordinal)) return null;
        return new SessionWindow(id, QueryHistory.Unescape(parts[2]), QueryHistory.Unescape(parts[3]),
            QueryHistory.Unescape(parts[4]), QueryHistory.Unescape(parts[5]), parts[1] == "1");
    }
}
