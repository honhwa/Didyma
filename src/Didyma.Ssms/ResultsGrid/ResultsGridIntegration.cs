using System;
using System.Collections.Generic;
using System.ComponentModel.Design;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.SqlServer.Management.UI.Grid;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Threading;

namespace Didyma.Ssms.ResultsGrid;

/// <summary>
/// Adds Didyma's features to the results grids of SSMS query windows. A query window is picked up
/// when it becomes the active document, its grids when it does and after every run. Each Results
/// page gets an <see cref="AggregatesBar"/>. Never throws into SSMS: a failure is logged once.
/// </summary>
internal static class ResultsGridIntegration
{
    private static readonly ConditionalWeakTable<object, object> s_windows = new();
    private static readonly ConditionalWeakTable<GridControl, AggregatesBar> s_grids = new();
    private static readonly ConditionalWeakTable<TabPage, AggregatesBar> s_bars = new();
    private static bool s_started;
    private static bool s_off;
    private static bool s_reported;
    private static GridInternals? s_internals;
    private static JoinableTaskFactory? s_jtf;
    private static DocumentEvents? s_events; // the shell keeps only a cookie

    /// <summary>The checked SSMS internals; null until the first query window is seen, or when they are missing.</summary>
    internal static GridInternals? Internals => s_internals;

    /// <summary>Call once on the UI thread; later calls do nothing. Also registers the grid's Copy as commands.</summary>
    public static void Start(AsyncPackage package)
    {
        if (s_started) return;
        s_started = true;
        try
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            s_jtf = package.JoinableTaskFactory;
            if (((IServiceProvider)package).GetService(typeof(IMenuCommandService)) is IMenuCommandService commands)
            {
                CopyAsCommands.Register(commands, package);
                ExportCommands.Register(commands, package);
                GridFindCommand.Register(commands, package);
                CellViewerWindow.Register(commands, package);
            }

            if (Package.GetGlobalService(typeof(SVsShellMonitorSelection)) is not IVsMonitorSelection selection)
            {
                Log.Info("The results grid features are off: the shell's selection service is not available.");
                return;
            }

            s_events = new DocumentEvents();
            ErrorHandler.ThrowOnFailure(selection.AdviseSelectionEvents(s_events, out _));
            if (ErrorHandler.Succeeded(selection.GetCurrentElementValue((uint)VSConstants.VSSELELEMID.SEID_DocumentFrame, out var frame)))
            {
                OnDocumentFrame(frame);
            }
        }
        catch (Exception ex)
        {
            Report(ex);
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetFocus();

    /// <summary>The results grid with keyboard focus; it keeps focus while its context menu is open.</summary>
    internal static GridControl? FocusedGrid()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return s_internals is { } internals && Control.FromHandle(GetFocus()) is GridControl grid && internals.ResultSet.IsInstanceOfType(grid.GridStorage)
            ? grid
            : null;
    }

    /// <summary>The Results page (tab) a grid sits on; null once the grid has left it.</summary>
    internal static TabPage? PageOf(Control grid)
    {
        var page = grid.Parent;
        while (page is not null and not TabPage) page = page.Parent;
        return (TabPage?)page;
    }

    /// <summary>Logs the first failure only: the grid handlers run on every selection change.</summary>
    internal static void Report(Exception ex)
    {
        if (s_reported) return;
        s_reported = true;
        Log.Error("A results grid feature failed; it may be missing from some grids.", ex);
    }

    private static void OnDocumentFrame(object? value)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (s_off || value is not IVsWindowFrame frame) return;
        try
        {
            if (ErrorHandler.Failed(frame.GetProperty((int)__VSFPROPID.VSFPROPID_DocView, out var editor)) || editor is null) return;
            if (!s_windows.TryGetValue(editor, out _))
            {
                var editorType = GridInternals.FindEditorType(editor.GetType());
                if (editorType is null) return; // not a query window

                if (s_internals is null)
                {
                    s_internals = GridInternals.Resolve(editorType);
                    s_off = s_internals is null;
                    if (s_off) return;
                    Log.Info("The aggregates bar is on for results grids.");
                }

                s_internals!.OnExecutionCompleted(editor, () => Scan(editor));
                s_windows.Add(editor, editor);
            }

            Scan(editor);
        }
        catch (Exception ex)
        {
            Report(ex);
        }
    }

    /// <summary>Attaches to the grids of a query window that are not attached yet.</summary>
    private static void Scan(object editor)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            if (s_internals!.TabHost.GetValue(editor) is not Control host) return;
            // Listed first: attaching adds the bar to the page, which must not happen mid-walk.
            foreach (var grid in Grids(host).ToList())
            {
                Attach(grid);
            }
        }
        catch (Exception ex)
        {
            Report(ex);
        }
    }

    /// <summary>The results grids inside <paramref name="parent"/>, in control order.</summary>
    internal static IEnumerable<GridControl> Grids(Control parent)
    {
        foreach (Control child in parent.Controls)
        {
            if (child is GridControl grid)
            {
                if (s_internals!.ResultSet.IsInstanceOfType(grid.GridStorage)) yield return grid;
            }
            else
            {
                foreach (var inner in Grids(child)) yield return inner;
            }
        }
    }

    private static void Attach(GridControl grid)
    {
        if (s_grids.TryGetValue(grid, out _)) return;
        if (PageOf(grid) is not { } page) return;

        var bar = s_bars.GetValue(page, p => new AggregatesBar(p));
        s_grids.Add(grid, bar);
#pragma warning disable VSTHRD010 // WinForms raises a control's events on its UI thread
        grid.SelectionChanged += (_, e) => Update(bar, grid, e.SelectedBlocks);
        grid.GotFocus += (_, _) => Update(bar, grid, grid.SelectedCells);
        grid.Disposed += (_, _) => bar.Forget(grid);
#pragma warning restore VSTHRD010
        // The bar is there with the results, before anything is selected.
        if (bar.Idle) Update(bar, grid, grid.SelectedCells);
    }

    private static void Update(AggregatesBar bar, GridControl grid, BlockOfCellsCollection? blocks)
    {
        try
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            bar.Show(grid, blocks, s_internals!, s_jtf!);
        }
        catch (Exception ex)
        {
            Report(ex);
        }
    }

    private sealed class DocumentEvents : IVsSelectionEvents
    {
        public int OnSelectionChanged(IVsHierarchy pHierOld, uint itemidOld, IVsMultiItemSelect pMISOld, ISelectionContainer pSCOld,
            IVsHierarchy pHierNew, uint itemidNew, IVsMultiItemSelect pMISNew, ISelectionContainer pSCNew) => VSConstants.S_OK;

        public int OnElementValueChanged(uint elementid, object varValueOld, object varValueNew)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (elementid == (uint)VSConstants.VSSELELEMID.SEID_DocumentFrame) OnDocumentFrame(varValueNew);
            return VSConstants.S_OK;
        }

        public int OnCmdUIContextChanged(uint dwCmdUICookie, int fActive) => VSConstants.S_OK;
    }
}
