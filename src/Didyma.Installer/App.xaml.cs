using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace Didyma.Installer;

/// <summary>
/// Starts the setup window, or with /quiet installs (or with /quiet /uninstall removes) Didyma
/// for every SSMS 22 found, without a window: for scripts and software deployment tools.
/// Exit codes: 0 done, 1 failed, 2 no SSMS 22, 3 SSMS is running.
/// With /update, which Didyma starts when SSMS closes, it waits for that and updates by itself; /ssms:&lt;SSMS.exe&gt; is the
/// SSMS it came from, and /restart opens that again afterwards.
/// </summary>
public partial class App : Application
{
    // Held until the program ends, or the update failed.
    private static Mutex? s_updating;
    private static EventWaitHandle? s_restartAsked;
    private static bool s_restart;

    /// <summary>Whether SSMS should be opened again after the update; a setup program started meanwhile may have asked for it.</summary>
    internal static bool RestartAsked => s_restart |= s_restartAsked?.WaitOne(0) == true;

    /// <summary>The update failed and its window stays open to say so: the next one may start.</summary>
    internal static void EndUpdate()
    {
        _ = RestartAsked; // kept for Try again
        s_updating?.Dispose();
        s_restartAsked?.Dispose();
        s_updating = null;
        s_restartAsked = null;
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var args = e.Args.Select(a => a.TrimStart('/', '-').ToLowerInvariant()).ToArray();
        if (args.Contains("update"))
        {
            Setup.StartedBy = args.FirstOrDefault(a => a.StartsWith("ssms:", StringComparison.Ordinal))?.Substring("ssms:".Length);
            await UpdateAsync(args.Contains("restart"));
            return;
        }

        if (!args.Contains("quiet") && !args.Contains("q"))
        {
            new MainWindow().Show();
            return;
        }

        Shutdown(await RunQuietAsync(uninstall: args.Contains("uninstall") || args.Contains("u")));
    }

    private async Task UpdateAsync(bool restart)
    {
        // Several SSMS windows closing one after another each start one; the first does the work, and hears when a later one wants a restart.
        s_restartAsked = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\Didyma-Setup-Restart");
        s_updating = new Mutex(true, @"Local\Didyma-Setup-Update", out var first);
        if (restart) s_restartAsked.Set();
        if (!first)
        {
            Shutdown();
            return;
        }

        // Out of sight until SSMS is gone. Other SSMS windows may stay open for hours; after a restart was asked for, the window says it waits for them.
        for (var waited = 0; Setup.SsmsIsRunning() && waited < 40; waited += RestartAsked ? 1 : 0) await Task.Delay(500);
        // SSMS may have closed because Windows is shutting down; Didyma offers the update again next time.
        if (Setup.WindowsIsClosing())
        {
            Shutdown();
            return;
        }

        new MainWindow { Updating = true }.Show();
    }

    private static async Task<int> RunQuietAsync(bool uninstall)
    {
        var targets = Setup.FindSsms();
        if (targets.Count == 0) return 2;
        if (Setup.SsmsIsRunning()) return 3;
        try
        {
            foreach (var ssms in targets)
            {
                if (uninstall) await Setup.UninstallAsync(ssms);
                else await Setup.InstallAsync(ssms);
            }

            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }
}
