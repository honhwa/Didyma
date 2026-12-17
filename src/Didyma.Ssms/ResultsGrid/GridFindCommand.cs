using System;
using System.ComponentModel.Design;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.OLE.Interop;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Constants = Microsoft.VisualStudio.OLE.Interop.Constants;

namespace Didyma.Ssms.ResultsGrid;

/// <summary>
/// Opens <see cref="GridFindWindow"/>: from the grid's right-click menu (Didyma › Find in Results),
/// and on Ctrl+F (Edit.Find) while a results grid has focus. Edit.Find is taken ahead of SSMS
/// only then, so Ctrl+F in the query text and everywhere else stays SSMS's own.
/// </summary>
internal sealed class GridFindCommand : IOleCommandTarget
{
    private readonly AsyncPackage _package;

    private GridFindCommand(AsyncPackage package) => _package = package;

    public static void Register(IMenuCommandService commands, AsyncPackage package)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var command = new OleMenuCommand((_, _) => Open(package), new CommandID(PackageIds.CommandSet, PackageIds.FindInGridCommandId));
        command.BeforeQueryStatus += (sender, _) =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            ((OleMenuCommand)sender).Enabled = ResultsGridIntegration.FocusedGrid() is not null;
        };
        commands.AddCommand(command);

        if (Package.GetGlobalService(typeof(SVsRegisterPriorityCommandTarget)) is IVsRegisterPriorityCommandTarget priority)
        {
            ErrorHandler.ThrowOnFailure(priority.RegisterPriorityCommandTarget(0, new GridFindCommand(package), out _));
        }
        else
        {
            Log.Info("Ctrl+F in the results grid is off: the shell's priority command service is not available.");
        }
    }

    private static void Open(AsyncPackage package)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (ResultsGridIntegration.FocusedGrid() is { } grid) GridFindWindow.Open(grid, package.JoinableTaskFactory);
    }

    // Asked for every command on every idle tick: the cheap checks come first.
    private static bool IsFindInGrid(Guid group, uint id)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return id == (uint)VSConstants.VSStd97CmdID.Find && group == VSConstants.GUID_VSStandardCommandSet97 && ResultsGridIntegration.FocusedGrid() is not null;
    }

    public int QueryStatus(ref Guid pguidCmdGroup, uint cCmds, OLECMD[] prgCmds, IntPtr pCmdText)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (cCmds != 1 || !IsFindInGrid(pguidCmdGroup, prgCmds[0].cmdID)) return (int)Constants.OLECMDERR_E_NOTSUPPORTED;
        prgCmds[0].cmdf = (uint)(OLECMDF.OLECMDF_SUPPORTED | OLECMDF.OLECMDF_ENABLED);
        return VSConstants.S_OK;
    }

    public int Exec(ref Guid pguidCmdGroup, uint nCmdID, uint nCmdexecopt, IntPtr pvaIn, IntPtr pvaOut)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (!IsFindInGrid(pguidCmdGroup, nCmdID)) return (int)Constants.OLECMDERR_E_NOTSUPPORTED;
        try
        {
            Open(_package);
        }
        catch (Exception ex)
        {
            ResultsGridIntegration.Report(ex);
        }

        return VSConstants.S_OK;
    }
}
