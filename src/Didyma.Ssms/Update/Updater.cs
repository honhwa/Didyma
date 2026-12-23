using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using Didyma.Core.Settings;
using Didyma.Core.Update;
using Didyma.Ssms.Options;
using EnvDTE;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Threading;
using Process = System.Diagnostics.Process;
using Task = System.Threading.Tasks.Task;

namespace Didyma.Ssms.Update;

/// <summary>
/// Keeps Didyma up to date from inside SSMS: asks GitHub for the newest release soon after SSMS starts and once a day,
/// offers it in the info bar, downloads its setup program and starts that when SSMS closes, since an extension cannot
/// be replaced while SSMS runs. Everything here is touched on the UI thread only; the network and the disk are not.
/// </summary>
internal static class Updater
{
    private const int SessionEnding = 0x2000; // SM_SHUTTINGDOWN

    private static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Didyma", "updates");

    private static readonly string Releases = Brand.Repository + "/releases/latest";

    private static DTE? s_dte;
    private static JoinableTaskFactory? s_jtf;
    private static CancellationToken s_closing;

    // DTE drops its event sources unless someone holds them.
    private static DTEEvents? s_dteEvents;

    private static IVsInfoBarUIElement? s_bar;
    private static UpdateManifest? s_offered;
    private static UpdateManifest? s_downloaded;
    private static bool s_asked;
    private static bool s_restart;
    private static bool s_exiting;

    /// <summary>The newest release, when it is newer than this Didyma and has been looked for.</summary>
    public static UpdateManifest? Newer { get; private set; }

    public static bool Checked { get; private set; }

    /// <summary>The newer version is downloaded and installs when SSMS closes.</summary>
    public static bool Ready => Newer is not null && s_downloaded == Newer;

    public static void Start(DTE dte, JoinableTaskFactory jtf, CancellationToken closing)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        s_dte = dte;
        s_jtf = jtf;
        s_closing = closing;
        s_dteEvents = dte.Events.DTEEvents;
        s_dteEvents.OnBeginShutdown += OnBeginShutdown;
        KnownUIContexts.ShellInitializedContext.WhenActivated(() => _ = jtf.RunAsync(WatchAsync));
    }

    /// <summary>Asks GitHub for the newest release; throws when it cannot.</summary>
    public static async Task CheckAsync()
    {
        using var response = await Web.Client.GetAsync(UpdateManifest.LatestUrl(Brand.Repository), s_closing);
        response.EnsureSuccessStatusCode();
        var newest = UpdateManifest.Parse(await response.Content.ReadAsStringAsync());
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(s_closing);
        Newer = newest.IsNewerThan(BuildInfo.Version) ? newest : null;
        Checked = true;
    }

    /// <summary>Downloads the setup program of <see cref="Newer"/> and checks it against the release's SHA-256; throws when either fails.</summary>
    /// <param name="asked">The user asked for this version, so it installs even with automatic updates off.</param>
    public static async Task DownloadAsync(bool asked)
    {
        // The offer may be days old, or its file have been published again since.
        if (asked) await CheckAsync();
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(s_closing);
        var update = Newer ?? throw new InvalidOperationException("There is no newer version.");
        await Task.Run(async () =>
        {
            var file = SetupFile(update);
            if (IsSetup(file, update)) return;

            using var response = await Web.Client.GetAsync(update.SetupUrl(Brand.Repository), s_closing);
            response.EnsureSuccessStatusCode();
            var setup = await response.Content.ReadAsByteArrayAsync();
            if (!update.Matches(setup)) throw new InvalidDataException("what arrived is not the file this release describes.");

            Directory.CreateDirectory(Folder);
            foreach (var old in Directory.GetFiles(Folder)) TryDelete(old);
            File.WriteAllBytes(file, setup);
        });
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(s_closing);
        s_downloaded = update;
        s_asked |= asked;
    }

    /// <summary>Closes SSMS as File > Exit does, unsaved queries asked about, installs the downloaded update and opens SSMS again.</summary>
    public static void Restart() => _ = s_jtf!.RunAsync(ExitForUpdateAsync);

    private static async Task ExitForUpdateAsync()
    {
        try
        {
            // Yields first, so a modal window that asked for this has finished closing.
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(alwaysYield: true, s_closing);
            if (!Ready || !IsSetup(SetupFile(s_downloaded!), s_downloaded!))
            {
                // An antivirus may have taken it away since. Said now, while SSMS is still open; OnBeginShutdown needs the same.
                s_downloaded = null;
                ShowFailure("the downloaded setup program is gone.", restart: true);
                return;
            }

            s_asked = s_restart = true;
            s_dte?.ExecuteCommand("File.Exit");
            if (s_exiting) return;
            // The user cancelled at the unsaved queries: it installs whenever SSMS closes.
            s_restart = false;
            Offer();
        }
        catch (Exception ex) when (!s_exiting)
        {
            s_restart = false;
            Log.Error("SSMS could not be closed for the update; it installs when you close SSMS.", ex);
        }
    }

    public static void ShowNotes(string version) => Process.Start($"{Brand.Repository}/releases/tag/v{version}");

    private static async Task WatchAsync()
    {
        try
        {
            // SSMS has enough to do while it starts.
            await Task.Delay(TimeSpan.FromSeconds(10), s_closing);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(s_closing);
            SayUpdated();
            while (true)
            {
                if (UserSettings.Current.Updates != UpdateMode.Off) await LookAsync();
                await Task.Delay(TimeSpan.FromDays(1), s_closing);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(s_closing);
            }
        }
        catch (OperationCanceledException)
        {
            // SSMS is closing.
        }
        catch (Exception ex)
        {
            Log.Error("Didyma does not look for updates this session.", ex);
        }
    }

    private static async Task LookAsync()
    {
        try
        {
            await CheckAsync();
            // Offered once per SSMS session: closing the bar means not now.
            if (Newer is null || Newer == s_offered) return;
            if (UserSettings.Current.Updates == UpdateMode.Automatic)
            {
                try
                {
                    await DownloadAsync(asked: false);
                }
                catch (Exception ex) when (!s_closing.IsCancellationRequested)
                {
                    // Offered below all the same: a proxy may refuse programs and nothing else.
                    Log.Info("The Didyma update could not be downloaded: " + ex.Message);
                }
            }

            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(s_closing);
            Offer();
        }
        catch (Exception ex) when (!s_closing.IsCancellationRequested)
        {
            // Offline or behind a proxy that says no: nothing to bother the user with.
            Log.Info("Didyma could not look for updates: " + ex.Message);
        }
    }

    /// <summary>Says there is a newer version and offers to install it, or that the downloaded one installs when SSMS closes.</summary>
    private static void Offer()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (Newer is not { } update) return;
        s_offered = update;
        var notes = new InfoBarHyperlink("What's new", (Action)(() => ShowNotes(update.Version.ToString())));
        if (Ready)
        {
            ShowBar($"Didyma {update.Version} is downloaded and installs when you close SSMS.",
                new InfoBarButton("Restart SSMS now", (Action)Restart), notes);
        }
        else
        {
            ShowBar($"Didyma {update.Version} is available. You have {BuildInfo.Version}.",
                new InfoBarButton("Update and restart SSMS", (Action)(() => Get(restart: true))),
                new InfoBarButton("Update when I close SSMS", (Action)(() => Get(restart: false))), notes);
        }
    }

    private static void Get(bool restart) => _ = s_jtf!.RunAsync(async () =>
    {
        try
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(s_closing);
            if (s_dte is not null) s_dte.StatusBar.Text = $"Downloading Didyma {Newer?.Version}…";
            await DownloadAsync(asked: true);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(s_closing);
            if (restart) Restart();
            else Offer();
        }
        catch (Exception ex) when (!s_closing.IsCancellationRequested)
        {
            Log.Error("The update could not be downloaded.", ex);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(s_closing);
            ShowFailure(ex.Message, restart);
        }
        finally
        {
            if (!s_closing.IsCancellationRequested)
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (s_dte is not null) s_dte.StatusBar.Text = "Ready";
            }
        }
    });

    private static void ShowFailure(string why, bool restart)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        ShowBar("The Didyma update could not be downloaded: " + why,
            new InfoBarButton("Try again", (Action)(() => Get(restart))),
            new InfoBarHyperlink("Download it yourself", (Action)(() => Process.Start(Releases))));
    }

    private static void ShowBar(string text, params InfoBarActionItem[] actions)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        s_bar?.Close();
        s_bar = InfoBar.Show(text, KnownMonikers.StatusInformation, () => s_bar = null, actions);
    }

    /// <summary>Once after an update: that it happened, with a way back to the query windows a restart closed.</summary>
    private static void SayUpdated()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var last = UserSettings.Current.LastVersion;
        if (last == BuildInfo.Version) return;
        var settings = UserSettings.Current.Clone();
        settings.LastVersion = BuildInfo.Version;
        UserSettings.Save(settings);
        if (!Version.TryParse(last, out var before) || before >= new Version(BuildInfo.Version)) return;
        ShowBar($"Didyma was updated to {BuildInfo.Version}.",
            new InfoBarButton("Restore my query windows", (Action)Sessions.SessionKeeper.RestoreLastSession),
            new InfoBarHyperlink("What's new", (Action)(() => ShowNotes(BuildInfo.Version))));
    }

    /// <summary>SSMS is closing for good: hands over to the setup program, which waits for it to be gone.</summary>
    private static void OnBeginShutdown()
    {
        s_exiting = true;
        try
        {
            if (!Ready || !(s_asked || UserSettings.Current.Updates == UpdateMode.Automatic)) return;
            // Windows would stop the setup program halfway when the user signs out or shuts down.
            if (GetSystemMetrics(SessionEnding) != 0) return;
            // Checked again: the file has been on the disk since the download.
            var file = SetupFile(s_downloaded!);
            if (!IsSetup(file, s_downloaded!)) throw new FileNotFoundException("Its downloaded setup program is gone.");
            var arguments = $"/update \"/ssms:{Process.GetCurrentProcess().MainModule.FileName}\"";
            Process.Start(new ProcessStartInfo(file, s_restart ? arguments + " /restart" : arguments) { UseShellExecute = false });
        }
        catch (Exception ex)
        {
            Log.Error("The Didyma update could not be started.", ex);
            // SSMS is closing, so nothing else can say it any more, and it would not open again as promised.
            if (s_asked) MessageBox.Show($"Didyma {s_downloaded?.Version} could not be installed. {ex.Message}\n\nYou can download and run its setup program yourself:\n{Releases}", "Didyma", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static string SetupFile(UpdateManifest update) => Path.Combine(Folder, $"Didyma-Setup-{update.Version}.exe");

    private static bool IsSetup(string file, UpdateManifest update) => File.Exists(file) && update.Matches(File.ReadAllBytes(file));

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Still running or being scanned: the next update tries again.
        }
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
}