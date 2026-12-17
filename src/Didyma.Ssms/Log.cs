using System;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Task = System.Threading.Tasks.Task;

namespace Didyma.Ssms;

/// <summary>
/// Writes to a "Didyma" pane in View > Output; errors also go to the SSMS activity log
/// (SSMS.exe /log). Callable from any thread; never throws.
/// </summary>
internal static class Log
{
    private static readonly Guid PaneGuid = new(PackageIds.OutputPaneGuidString);
    private static IVsOutputWindowPane? s_pane;

    public static void Info(string message) => Write(message, isError: false);

    public static void Error(string message, Exception? exception = null) =>
        Write(exception is null ? message : $"{message}{Environment.NewLine}{exception}", isError: true);

    private static void Write(string message, bool isError)
    {
#pragma warning disable VSSDK007 // fire and forget: a lost log line at shutdown is acceptable
        _ = ThreadHelper.JoinableTaskFactory.RunAsync(() => WriteAsync(message, isError));
#pragma warning restore VSSDK007
    }

    private static async Task WriteAsync(string message, bool isError)
    {
        try
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (isError)
            {
                ActivityLog.TryLogError(PackageIds.DisplayName, message);
            }

            Pane()?.OutputStringThreadSafe($"{DateTime.Now:HH:mm:ss} {(isError ? "ERROR " : "")}{message}{Environment.NewLine}");
        }
        catch
        {
            // Nothing sensible is left to do when logging itself fails.
        }
    }

    private static IVsOutputWindowPane? Pane()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (s_pane is null && Package.GetGlobalService(typeof(SVsOutputWindow)) is IVsOutputWindow output)
        {
            var guid = PaneGuid;
            if (output.GetPane(ref guid, out s_pane) != VSConstants.S_OK || s_pane is null)
            {
                output.CreatePane(ref guid, PackageIds.DisplayName, fInitVisible: 1, fClearWithSolution: 0);
                output.GetPane(ref guid, out s_pane);
            }
        }

        return s_pane;
    }
}
