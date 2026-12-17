using System;
using System.Collections.Generic;
using System.ComponentModel.Design;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.Management.UI.Grid;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Threading;
using Didyma.Core.Results;
using Didyma.Ssms.Editor;
using Didyma.Ssms.Execution;

namespace Didyma.Ssms.ResultsGrid;

/// <summary>
/// Results grid right-click > Didyma > Export to Excel writes the focused grid's whole result set
/// to an .xlsx file; Send to #temp Table creates a #temp table in the query window's own session
/// and fills it with the selection. Both stream the rows off the UI thread with progress in the
/// status bar. While one works on a query window, runs in that window wait (<see cref="BlocksRun"/>):
/// a run would dispose the grid being read, and share the connection being written to.
/// </summary>
internal static class ExportCommands
{
    private const string ExportText = "Export to Excel...";
    private const string CancelExportText = "Cancel Excel Export";

    // The query windows an export or a send is working on; UI thread only.
    private static readonly List<object> s_busy = new();
    private static CancellationTokenSource? s_export;

    public static void Register(IMenuCommandService commands, AsyncPackage package)
    {
#pragma warning disable VSTHRD010 // menu commands run on the UI thread, and Add checks it before calling these
        var export = CopyAsCommands.Add(commands, PackageIds.ExportToExcelCommandId, () => ExportOrCancel(package));
        export.BeforeQueryStatus += (_, _) => export.Text = s_export is null ? ExportText : CancelExportText;
        CopyAsCommands.Add(commands, PackageIds.SendToTempTableCommandId, () => SendToTempTable(package));
#pragma warning restore VSTHRD010
    }

    /// <summary>Called before Query.Execute runs: true, after saying why, when an export or a send is working on the active query window.</summary>
    public static bool BlocksRun()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (s_busy.Count == 0 || ActiveQueryWindow() is not { } window || !s_busy.Contains(window)) return false;
        CopyAsCommands.Message(ServiceProvider.GlobalProvider, "Didyma is still reading this window's results. Run the query when the status bar says it is done, or cancel an Excel export from the grid's Didyma menu.");
        return true;
    }

    private static void ExportOrCancel(AsyncPackage package)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (s_export is { } running)
        {
            running.Cancel();
            return;
        }

        // Read before the dialog takes the focus from the grid; the row count is the one at this moment.
        var internals = ResultsGridIntegration.Internals;
        var grid = ResultsGridIntegration.FocusedGrid();
        if (internals is null || grid is null || GridSelection.Whole(grid, internals) is not { } rows || Window(package, grid, internals) is not { } window) return;

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export to Excel",
            Filter = "Excel workbook|*.xlsx",
            FileName = "Results.xlsx",
            DefaultExt = ".xlsx",
            AddExtension = true,
        };
        if (dialog.ShowDialog() != true) return;

        var path = dialog.FileName;
        var cancellation = s_export = new CancellationTokenSource();
        s_busy.Add(window);
#pragma warning disable VSSDK007 // fire and forget: every outcome is reported
        _ = package.JoinableTaskFactory.RunAsync(async () =>
        {
            try
            {
                var total = rows.RowCount;
                long done = 0;
                IEnumerable<string?[]> Counted()
                {
                    foreach (var row in rows.Rows(internals))
                    {
                        cancellation.Token.ThrowIfCancellationRequested();
                        Interlocked.Increment(ref done);
                        yield return row;
                    }
                }

                await RunWithProgressAsync(package.JoinableTaskFactory, total, () => Interlocked.Read(ref done), n => $"exporting {N(n)} of {N(total)} rows…",
                    () => WriteWorkbook(path, rows.ReadHeader(internals), Counted()));
                CopyAsCommands.Status($"exported {N(total)} rows to {path}.");
            }
            catch (OperationCanceledException)
            {
                await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                CopyAsCommands.Status("Excel export cancelled.");
            }
            catch (Exception ex)
            {
                await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                Fail(package, "The Excel export stopped", ex);
            }
            finally
            {
                await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                s_busy.Remove(window);
                s_export = null;
                cancellation.Dispose();
            }
        });
#pragma warning restore VSSDK007
    }

    private static void WriteWorkbook(string path, ResultTable header, IEnumerable<string?[]> rows)
    {
        var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
        try
        {
            using (file) XlsxWriter.Write(file, header.Columns, header.Types, rows);
        }
        catch
        {
            // Cancelled or failed, a half-written workbook is of no use.
            File.Delete(path);
            throw;
        }
    }

    private static void SendToTempTable(AsyncPackage package)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        // Read before the prompt takes the focus from the grid.
        var internals = ResultsGridIntegration.Internals;
        var grid = ResultsGridIntegration.FocusedGrid();
        if (internals is null || grid is null || GridSelection.Capture(grid, grid.SelectedCells, internals) is not { } selection ||
            Window(package, grid, internals) is not { } window)
        {
            return;
        }

        var refusal = s_busy.Contains(window) ? "Didyma is still reading this window's results. Send the rows when the status bar says it is done."
            : RunWatcher.IsRunning(window) ? "A query is running in this window. Send the rows when it has finished."
            : RunWatcher.Connection(window) is null ? "This query window is not connected. Connect it, then send the rows again."
            : null;
        if (refusal is not null)
        {
            CopyAsCommands.Message(package, refusal);
            return;
        }

        if (RenamePrompt.Ask(null, "#Results", "Send to #temp table") is not { } typed || ResultFormatter.TempTableName(typed) is not { } name ||
            RunWatcher.Connection(window) is not { } connection)
        {
            return;
        }

        var header = selection.ReadHeader(internals);
        var total = selection.RowCount;
        s_busy.Add(window);
#pragma warning disable VSSDK007 // fire and forget: every outcome is reported
        _ = package.JoinableTaskFactory.RunAsync(async () =>
        {
            try
            {
                using var reader = new GridDataReader(selection.Rows(internals), header.Types);
                await RunWithProgressAsync(package.JoinableTaskFactory, total, () => reader.RowsRead, n => $"sending {N(n)} of {N(total)} rows to {name}…", () =>
                {
                    using (var open = new SqlCommand("SELECT @@TRANCOUNT;", connection))
                    {
                        if (open.ExecuteScalar() is > 0)
                        {
                            throw new InvalidOperationException("this window's session has a transaction open, which a bulk load cannot join. Commit or roll it back, then send the rows again.");
                        }
                    }

                    using (var create = new SqlCommand(ResultFormatter.CreateTempTable(header, name), connection)) create.ExecuteNonQuery();
                    using var bulk = new SqlBulkCopy(connection) { DestinationTableName = name, BulkCopyTimeout = 0 };
                    bulk.WriteToServer(reader);
                });
                CopyAsCommands.Status($"sent {N(total)} rows to {name} in this window's session.");
            }
            catch (Exception ex)
            {
                await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                Fail(package, $"The rows were not sent to {name}", ex);
            }
            finally
            {
                await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                s_busy.Remove(window);
            }
        });
#pragma warning restore VSSDK007
    }

    /// <summary>
    /// Runs <paramref name="work"/> off the UI thread while the status bar shows <paramref name="text"/>
    /// of the rows <paramref name="done"/> so far, with its progress bar; ends on the UI thread.
    /// </summary>
    private static async Task RunWithProgressAsync(JoinableTaskFactory jtf, long total, Func<long> done, Func<long, string> text, Action work)
    {
        await jtf.SwitchToMainThreadAsync();
        var bar = Package.GetGlobalService(typeof(SVsStatusbar)) as IVsStatusbar;
        uint cookie = 0;
        var task = Task.Run(work);
        try
        {
            while (await Task.WhenAny(task, Task.Delay(250)) != task)
            {
                await jtf.SwitchToMainThreadAsync();
                var count = Math.Min(done(), total);
                bar?.Progress(ref cookie, 1, $"{PackageIds.DisplayName}: {text(count)}", (uint)count, (uint)total);
            }

            await task;
        }
        finally
        {
            await jtf.SwitchToMainThreadAsync();
            bar?.Progress(ref cookie, 0, "", 0, 0);
        }
    }

    /// <summary>The query window (SqlScriptEditorControl) of a focused grid: the active document, checked to hold the grid.</summary>
    private static object? Window(AsyncPackage package, GridControl grid, GridInternals internals)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (ActiveQueryWindow() is { } window && internals.TabHost.GetValue(window) is Control host && host.Contains(grid)) return window;
        CopyAsCommands.Message(package, "Didyma could not tell which query window this grid belongs to.");
        return null;
    }

    private static object? ActiveQueryWindow()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return Package.GetGlobalService(typeof(SVsShellMonitorSelection)) is IVsMonitorSelection selection &&
               ErrorHandler.Succeeded(selection.GetCurrentElementValue((uint)VSConstants.VSSELELEMID.SEID_DocumentFrame, out var value)) &&
               value is IVsWindowFrame frame && ErrorHandler.Succeeded(frame.GetProperty((int)__VSFPROPID.VSFPROPID_DocView, out var view)) &&
               view is not null && GridInternals.FindEditorType(view.GetType()) is not null
            ? view
            : null;
    }

    private static void Fail(AsyncPackage package, string what, Exception ex)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        // The user can act on these (the file open in Excel, a value the server refuses); anything else is a bug worth its stack.
        if (ex is not (IOException or UnauthorizedAccessException or SqlException or FormatException or InvalidOperationException)) Log.Error(what + ".", ex);
        CopyAsCommands.Message(package, $"{what}: {ex.Message}");
    }

    private static string N(long count) => count.ToString("N0", CultureInfo.InvariantCulture);
}
