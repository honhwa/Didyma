using System;
using Didyma.Core.Sessions;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Task = System.Threading.Tasks.Task;

namespace Didyma.Ssms.Sessions;

/// <summary>
/// The offer, in the main window's info bar, to restore a session that ended in a crash. However
/// it is answered (Restore, Dismiss or its close button) the session is marked, so it is offered once.
/// </summary>
internal sealed class RestoreInfoBar : IVsInfoBarUIEvents
{
    private const string Restore = "restore";

    private readonly Session _session;
    private uint _cookie;

    private RestoreInfoBar(Session session) => _session = session;

    public static void Show(Session session, int windows)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (Package.GetGlobalService(typeof(SVsShell)) is not IVsShell shell ||
            ErrorHandler.Failed(shell.GetProperty((int)__VSSPROPID7.VSSPROPID_MainWindowInfoBarHost, out var value)) || value is not IVsInfoBarHost host ||
            Package.GetGlobalService(typeof(SVsInfoBarUIFactory)) is not IVsInfoBarUIFactory factory)
        {
            Log.Info($"SSMS closed unexpectedly. Didyma > Restore Last Session reopens its {windows} query windows.");
            return;
        }

        var model = new InfoBarModel(
            new[] { new InfoBarTextSpan($"SSMS closed unexpectedly. Restore {windows} query window{(windows == 1 ? "" : "s")}?") },
            new[] { new InfoBarButton("Restore", Restore), new InfoBarButton("Dismiss") },
            KnownMonikers.StatusWarning);
        var element = factory.CreateInfoBar(model);
        var events = new RestoreInfoBar(session);
        element.Advise(events, out events._cookie);
        host.AddInfoBar(element);
    }

    public void OnActionItemClicked(IVsInfoBarUIElement element, IVsInfoBarActionItem item)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (Equals(item.ActionContext, Restore)) SessionKeeper.Restore(_session);
        element.Close();
    }

    public void OnClosed(IVsInfoBarUIElement element)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        element.Unadvise(_cookie);
        _ = Task.Run(() =>
        {
            try
            {
                _session.MarkClosed();
            }
            catch (Exception ex)
            {
                Log.Error("The restored session could not be marked; it may be offered again.", ex);
            }
        });
    }
}
