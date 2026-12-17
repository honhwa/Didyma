using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace Didyma.Ssms.Sessions;

/// <summary>Didyma > Close Unmodified Query Windows: closes every query window without unsaved edits, results and all.</summary>
internal static class CloseUnmodifiedCommand
{
    public static void Run()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var closed = 0;
        foreach (var (frame, _) in QueryWindows.All())
        {
            if (!QueryWindows.IsDirty(frame) && ErrorHandler.Succeeded(frame.CloseFrame((uint)__FRAMECLOSE.FRAMECLOSE_NoSave))) closed++;
        }

        Log.Info(closed == 0 ? "There is no unmodified query window to close." : $"Closed {closed} unmodified query window{(closed == 1 ? "" : "s")}.");
    }
}
