using System;
using Didyma.Core.Sessions;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Shell;
using Task = System.Threading.Tasks.Task;

namespace Didyma.Ssms.Sessions;

/// <summary>
/// The offer, in the main window's info bar, to restore a session that ended in a crash. However
/// it is answered (Restore, Dismiss or its close button) the session is marked, so it is offered once.
/// </summary>
internal static class RestoreInfoBar
{
    public static void Show(Session session, int windows)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var shown = InfoBar.Show(
            $"SSMS closed unexpectedly. Restore {windows} query window{(windows == 1 ? "" : "s")}?",
            KnownMonikers.StatusWarning,
            () => _ = Task.Run(() => Mark(session)),
            new InfoBarButton("Restore", (Action)(() => SessionKeeper.Restore(session))),
            new InfoBarButton("Dismiss"));
        if (shown is null) Log.Info($"SSMS closed unexpectedly. Didyma > Restore Last Session reopens its {windows} query windows.");
    }

    private static void Mark(Session session)
    {
        try
        {
            session.MarkClosed();
        }
        catch (Exception ex)
        {
            Log.Error("The restored session could not be marked; it may be offered again.", ex);
        }
    }
}