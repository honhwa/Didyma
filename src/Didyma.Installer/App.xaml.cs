using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;

namespace Didyma.Installer;

/// <summary>
/// Starts the setup window, or with /quiet installs (or with /quiet /uninstall removes) Didyma
/// for every SSMS 22 found, without a window: for scripts and software deployment tools.
/// Exit codes: 0 done, 1 failed, 2 no SSMS 22, 3 SSMS is running.
/// </summary>
public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var args = e.Args.Select(a => a.TrimStart('/', '-').ToLowerInvariant()).ToArray();
        if (!args.Contains("quiet") && !args.Contains("q"))
        {
            new MainWindow().Show();
            return;
        }

        Shutdown(await RunQuietAsync(uninstall: args.Contains("uninstall") || args.Contains("u")));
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
