using Microsoft.SqlServer.Management.Smo.RegSvrEnum;
using Microsoft.SqlServer.Management.UI.ConnectionDlg;
using Microsoft.SqlServer.Management.UI.VSIntegration;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.TextManager.Interop;

namespace Didyma.Ssms;

/// <summary>
/// Finds the SSMS query window behind a text view, and its connection, through public SSMS
/// interfaces: the window's document view is an <see cref="IVsCodeWindow"/> over the text view
/// and an <see cref="ISqlToolsWindowWithConnectionState"/> that knows its connection.
/// </summary>
internal static class QueryWindows
{
    /// <summary>The document window showing <paramref name="view"/>; null when there is none (yet).</summary>
    public static IVsWindowFrame? FrameOf(IVsTextView view)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (Package.GetGlobalService(typeof(SVsUIShell)) is not IVsUIShell shell ||
            ErrorHandler.Failed(shell.GetDocumentWindowEnum(out var frames)) || frames is null)
        {
            return null;
        }

        var one = new IVsWindowFrame[1];
        while (frames.Next(1, one, out var fetched) == VSConstants.S_OK && fetched == 1)
        {
            if (ErrorHandler.Succeeded(one[0].GetProperty((int)__VSFPROPID.VSFPROPID_DocView, out var docView)) && docView is IVsCodeWindow code &&
                ((ErrorHandler.Succeeded(code.GetPrimaryView(out var primary)) && primary == view) ||
                 (ErrorHandler.Succeeded(code.GetSecondaryView(out var secondary)) && secondary == view)))
            {
                return one[0];
            }
        }

        return null;
    }

    /// <summary>The query window (SSMS's SqlScriptEditorControl) shown in <paramref name="frame"/>; null for other documents.</summary>
    public static ISqlToolsWindowWithConnectionState? Window(IVsWindowFrame frame)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return ErrorHandler.Succeeded(frame.GetProperty((int)__VSFPROPID.VSFPROPID_DocView, out var docView)) ? docView as ISqlToolsWindowWithConnectionState : null;
    }

    /// <summary>The window's connection; null when it is not connected.</summary>
    public static UIConnectionInfo? Connection(ISqlToolsWindowWithConnectionState window)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return window.IsConnected && window.Connection is { } info && !string.IsNullOrEmpty(info.ServerName) ? info : null;
    }

    /// <summary>The database the window is set to; "" when unknown.</summary>
    public static string Database(UIConnectionInfo info) => UIConnectionInfoUtil.GetDatabaseName(info) ?? "";
}
