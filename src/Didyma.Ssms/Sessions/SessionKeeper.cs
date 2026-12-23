using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using Didyma.Core.Sessions;
using Didyma.Ssms.Options;
using EnvDTE;
using Microsoft.SqlServer.Management.Smo.RegSvrEnum;
using Microsoft.SqlServer.Management.UI.ConnectionDlg;
using Microsoft.SqlServer.Management.UI.VSIntegration;
using Microsoft.SqlServer.Management.UI.VSIntegration.Editors;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.TextManager.Interop;
using Microsoft.VisualStudio.Threading;
using Task = System.Threading.Tasks.Task;
using TaskScheduler = System.Threading.Tasks.TaskScheduler;

namespace Didyma.Ssms.Sessions;

/// <summary>
/// Autosaves the open query windows into this run's session under %APPDATA%\Didyma\sessions,
/// marks a clean exit, offers the windows back after a crash, and restores the last session on
/// request. The UI thread only takes immutable text snapshots; reading and writing them is done
/// off it. Never writes credentials: a window comes back on a connection this session already has.
/// </summary>
internal static class SessionKeeper
{
    public static readonly string Root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Didyma", "sessions");

    private const int Keep = 5;

    // shortcut: windows over 2M characters (~2 MB) are not autosaved, to keep each save quick; raise it if they are missed.
    private const int MaxText = 2_000_000;

    /// <summary>What the UI thread hands to the save: <see cref="Text"/> is immutable, so it is read off the UI thread.</summary>
    private sealed record Seen(string Id, string Caption, string Moniker, string Server, string Database, bool Dirty, ITextSnapshot Text);

    private static JoinableTaskFactory? s_jtf;
    private static SessionStore? s_store;
    private static Session? s_session;
    private static DispatcherTimer? s_timer;

    // DTE drops its event sources unless someone holds them.
    private static DTEEvents? s_dteEvents;

    private static readonly ConditionalWeakTable<object, string> s_ids = new();
    private static int s_lastId;

    // Touched only by Save, and saves run one at a time (see s_saving).
    private static readonly Dictionary<string, int> s_savedVersions = new();
    private static IReadOnlyList<SessionWindow> s_savedWindows = Array.Empty<SessionWindow>();
    private static bool s_failing;
    private static Task s_saving = Task.CompletedTask;

    public static void Start(DTE dte, JoinableTaskFactory jtf)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        s_jtf = jtf;
        s_dteEvents = dte.Events.DTEEvents;
        s_dteEvents.OnBeginShutdown += OnBeginShutdown;

        _ = jtf.RunAsync(async () =>
        {
            try
            {
                await TaskScheduler.Default;
                var store = new SessionStore(Root, Keep);
                var session = store.Begin(DateTime.UtcNow);
                var previous = store.Previous(session);
                var lost = previous is { Closed: false } ? previous.Windows().Count : 0;

                await jtf.SwitchToMainThreadAsync();
                s_store = store;
                s_session = session;
                s_timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = Interval() };
                s_timer.Tick += (_, _) => Tick();
                s_timer.Start();
                if (lost > 0 && UserSettings.Current.OfferRestoreAfterCrash) RestoreInfoBar.Show(previous!, lost);
            }
            catch (Exception ex)
            {
                Log.Error("Query windows are not autosaved this session.", ex);
            }
        });
    }

    /// <summary>Didyma > Restore Last Session: the windows of the newest earlier session, however it ended.</summary>
    public static void RestoreLastSession()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (s_store is not { } store || s_session is not { } current)
        {
            Log.Info("Sessions are not ready yet; try again in a moment.");
            return;
        }

        RestoreFrom(() => store.Previous(current));
    }

    /// <summary>Reopens the windows of <paramref name="session"/>; reading them leaves the UI thread.</summary>
    public static void Restore(Session session)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        RestoreFrom(() => session);
    }

    private static void RestoreFrom(Func<Session?> find)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (s_jtf is not { } jtf) return;
        _ = jtf.RunAsync(async () =>
        {
            try
            {
                await TaskScheduler.Default;
                var session = find();
                var windows = session?.Windows().Select(w => (Window: w, Text: session.Text(w)))
                    .Where(w => !w.Window.HasCopy || w.Text is not null).ToList();

                await jtf.SwitchToMainThreadAsync();
                if (windows is null || windows.Count == 0)
                {
                    Log.Info("There is no earlier session with query windows to restore.");
                    return;
                }

                Reopen(windows);
            }
            catch (Exception ex)
            {
                Log.Error("The session could not be restored.", ex);
            }
        });
    }

    private static void Reopen(IReadOnlyList<(SessionWindow Window, string? Text)> windows)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var factory = ServiceCache.ScriptFactory;
        var dte = Package.GetGlobalService(typeof(DTE)) as DTE;
        var reopened = 0;
        foreach (var (window, text) in windows)
        {
            try
            {
                // Looked up for each: a server connected to for one window serves the next ones.
                var connections = Connections();
                var match = SessionRestore.Match(window, connections.Select(c => (c.ServerName, QueryWindows.Database(c))).ToList());
                var info = match < 0 ? null : connections[match].Copy();
                if (info is not null && window.Database.Length > 0) UIConnectionInfoUtil.SetDatabaseName(info, window.Database);
                // SSMS asks where to connect without saying for which window.
                if (info is null && window.Server.Length > 0 && dte is not null) dte.StatusBar.Text = $"{window.Caption} was connected to {window.Server}";

                if (text is null)
                {
                    // A saved file without unsaved edits: the file itself is current.
                    if (!File.Exists(window.FilePath)) continue;
                    if (info is not null) factory.CreateNewScript(window.FilePath, info, null);
                    else VsShellUtilities.OpenDocument(ServiceProvider.GlobalProvider, window.FilePath);
                }
                else
                {
                    // A new window even for a file's copy, so the file on disk is never overwritten.
                    if (info is not null) factory.CreateNewBlankScript(ScriptType.Sql, info, null);
                    else factory.CreateNewBlankScript(ScriptType.Sql);
                    if (dte?.ActiveDocument?.Selection is not TextSelection selection) continue;
                    selection.Insert(SessionRestore.Text(window, text, info is not null), (int)vsInsertFlags.vsInsertFlagsInsertAtStart);
                }

                reopened++;
            }
            catch (Exception ex)
            {
                Log.Error($"The query window {window.Caption} could not be restored.", ex);
            }
        }

        Log.Info($"Restored {reopened} of {windows.Count} query windows.");
    }

    /// <summary>The connections this session has: the open query windows', and the active window's (Object Explorer's selection when it is active).</summary>
    private static List<UIConnectionInfo> Connections()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var connections = QueryWindows.All().Select(w => QueryWindows.Connection(w.Window)).Where(c => c is not null).Select(c => c!).ToList();
        try
        {
            if (ServiceCache.ScriptFactory?.CurrentlyActiveWndConnectionInfo?.UIConnectionInfo is { } active && !string.IsNullOrEmpty(active.ServerName))
            {
                connections.Add(active);
            }
        }
        catch (Exception ex)
        {
            Log.Error("The active window's connection could not be read.", ex);
        }

        return connections;
    }

    private static TimeSpan Interval() => TimeSpan.FromSeconds(UserSettings.Current.AutosaveSeconds);

    private static void Tick()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        s_timer!.Interval = Interval();
        if (!UserSettings.Current.AutosaveQueries || s_session is not { } session || !s_saving.IsCompleted) return;
        var seen = Look();
        s_saving = Task.Run(() => Save(session, seen));
    }

    /// <summary>
    /// Takes the last save and marks the clean exit. DTE's OnBeginShutdown rather than package
    /// disposal: it comes once SSMS has asked about unsaved files and is closing for good, while the
    /// query windows are still open; by disposal they are gone.
    /// </summary>
    private static void OnBeginShutdown()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        s_timer?.Stop();
        if (s_session is not { } session) return;
        var seen = UserSettings.Current.AutosaveQueries ? Look() : new List<Seen>();
        // The mark does not wait for the save: a slow save must not leave a clean exit looking like a crash.
        var marked = Task.Run(session.MarkClosed);
        // No windows left means they closed before this event; the last autosave then stands.
        var saved = s_saving.ContinueWith(_ => { if (seen.Count > 0) Save(session, seen); }, TaskScheduler.Default);

        // The one wait on the disk: the process may end before a background write lands.
        try
        {
#pragma warning disable VSTHRD002 // the tasks run on the thread pool and never need this thread
            Task.WaitAll(new[] { marked, saved }, TimeSpan.FromSeconds(3));
#pragma warning restore VSTHRD002
        }
        catch (Exception ex)
        {
            Log.Error("The clean exit could not be recorded.", ex);
        }
    }

    /// <summary>The open query windows, without touching the disk.</summary>
    private static List<Seen> Look()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var seen = new List<Seen>();
        var adapters = (Package.GetGlobalService(typeof(SComponentModel)) as IComponentModel)?.GetService<IVsEditorAdaptersFactoryService>();
        if (adapters is null) return seen;

        foreach (var (frame, window) in QueryWindows.All())
        {
            try
            {
                if (window is not IVsCodeWindow code || ErrorHandler.Failed(code.GetBuffer(out var lines)) ||
                    adapters.GetDocumentBuffer(lines)?.CurrentSnapshot is not { } snapshot || snapshot.Length > MaxText)
                {
                    continue;
                }

                var info = QueryWindows.Connection(window);
                seen.Add(new Seen(
                    s_ids.GetValue(window, _ => "w" + ++s_lastId),
                    Property(frame, __VSFPROPID.VSFPROPID_Caption),
                    Property(frame, __VSFPROPID.VSFPROPID_pszMkDocument),
                    info?.ServerName ?? "",
                    info is null ? "" : QueryWindows.Database(info),
                    QueryWindows.IsDirty(frame),
                    snapshot));
            }
            catch (Exception ex)
            {
                Log.Error("A query window could not be read for the autosave.", ex);
            }
        }

        return seen;
    }

    private static string Property(IVsWindowFrame frame, __VSFPROPID property)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return ErrorHandler.Succeeded(frame.GetProperty((int)property, out var value)) && value is string text ? text : "";
    }

    /// <summary>Off the UI thread: writes the text of each window changed since the last save, then the list.</summary>
    private static void Save(Session session, IReadOnlyList<Seen> seen)
    {
        try
        {
            var windows = new List<SessionWindow>();
            foreach (var s in seen)
            {
                // Same rule as the closed-tab recorder: a new query lives in a temporary file, or none.
                var file = File.Exists(s.Moniker) && !s.Moniker.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase) ? s.Moniker : "";
                var hasCopy = file.Length == 0 || s.Dirty;
                var version = s.Text.Version.VersionNumber;
                if (hasCopy && (!s_savedVersions.TryGetValue(s.Id, out var saved) || saved != version))
                {
                    var text = s.Text.GetText();
                    if (file.Length == 0 && string.IsNullOrWhiteSpace(text)) continue;
                    session.SaveText(s.Id, text);
                    s_savedVersions[s.Id] = version;
                }

                windows.Add(new SessionWindow(s.Id, s.Caption.TrimEnd('*', ' '), file, s.Server, s.Database, hasCopy));
            }

            foreach (var gone in s_savedVersions.Keys.Except(windows.Where(w => w.HasCopy).Select(w => w.Id)).ToList()) s_savedVersions.Remove(gone);
            if (!windows.SequenceEqual(s_savedWindows))
            {
                session.SaveWindows(windows);
                s_savedWindows = windows;
            }

            s_failing = false;
        }
        catch (Exception ex)
        {
            // Once per run of failures: a full disk would otherwise log every few seconds.
            if (!s_failing) Log.Error("Query windows could not be autosaved.", ex);
            s_failing = true;
        }
    }
}
