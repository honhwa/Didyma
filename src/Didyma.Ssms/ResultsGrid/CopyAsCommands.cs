using System;
using System.ComponentModel.Design;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using EnvDTE;
using Microsoft.SqlServer.Management.UI.VSIntegration;
using Microsoft.SqlServer.Management.UI.VSIntegration.Editors;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Didyma.Core.Results;

namespace Didyma.Ssms.ResultsGrid;

/// <summary>
/// Results grid right-click > Didyma > Copy as: the focused grid's selection as CSV, TSV for
/// Excel, JSON, XML, HTML, Markdown, its column names (with types), an IN list, INSERT, UPDATE or
/// WHERE scripts or a #temp script, on the clipboard. Script to New Window opens the scripts in a
/// new query window instead, and Save Selection As writes any format to a file. The menu
/// placement is in DidymaPackage.vsct; the cells are read off the UI thread.
/// </summary>
internal static class CopyAsCommands
{
    private const string TempTable = "#Results";
    // A placeholder to replace: the grid cannot tell which table a row came from.
    private const string UpdateTarget = "[dbo].[TableName]";

    private enum Target
    {
        Clipboard,
        NewWindow,
        File,
    }

    /// <param name="Name">For the status bar: "copied 12 row(s) as {Name}".</param>
    /// <param name="Filter">Its entry in the Save Selection As dialog, "label|*.ext".</param>
    /// <param name="HeaderOnly">Needs only the column names and types, so no row is read and any selection size works.</param>
    /// <param name="WindowId">Its Script to New Window command; 0 when it is not a script.</param>
    private sealed record Format(int Id, string Name, string Filter, Func<ResultTable, string> Write, bool HeaderOnly = false, int WindowId = 0);

    private static readonly Format[] Formats =
    {
        new(PackageIds.CopyAsCsvCommandId, "CSV", "CSV|*.csv", ResultFormatter.Csv),
        new(PackageIds.CopyAsTsvCommandId, "TSV for Excel", "TSV for Excel|*.tsv", ResultFormatter.TsvForExcel),
        new(PackageIds.CopyAsJsonCommandId, "JSON", "JSON|*.json", ResultFormatter.Json),
        new(PackageIds.CopyAsXmlCommandId, "XML", "XML|*.xml", ResultFormatter.Xml),
        new(PackageIds.CopyAsHtmlCommandId, "HTML", "HTML table|*.html", ResultFormatter.Html),
        new(PackageIds.CopyAsMarkdownCommandId, "Markdown", "Markdown|*.md", ResultFormatter.Markdown),
        new(PackageIds.CopyColumnNamesCommandId, "column names", "Column names|*.txt", ResultFormatter.ColumnNames, HeaderOnly: true),
        new(PackageIds.CopyColumnNamesAndTypesCommandId, "column names and types", "Column names and types|*.sql", ResultFormatter.ColumnNamesAndTypes, HeaderOnly: true),
        new(PackageIds.CopyAsInListCommandId, "an IN list", "IN list|*.sql", ResultFormatter.InList),
        new(PackageIds.CopyAsWhereInCommandId, "WHERE ... IN", "WHERE ... IN|*.sql", ResultFormatter.WhereIn, WindowId: PackageIds.ScriptWhereInToWindowCommandId),
        new(PackageIds.CopyAsWhereRowsCommandId, "WHERE row conditions", "WHERE row conditions|*.sql", ResultFormatter.WhereRows, WindowId: PackageIds.ScriptWhereRowsToWindowCommandId),
        new(PackageIds.CopyAsInsertsCommandId, "INSERT statements", "INSERT statements|*.sql", table => ResultFormatter.Inserts(table, TempTable), WindowId: PackageIds.ScriptInsertsToWindowCommandId),
        new(PackageIds.CopyAsUpdatesCommandId, "UPDATE statements", "UPDATE statements|*.sql", table => ResultFormatter.Updates(table, UpdateTarget), WindowId: PackageIds.ScriptUpdatesToWindowCommandId),
        new(PackageIds.CopyAsTempTableCommandId, "a #temp script", "#temp script|*.sql", table => ResultFormatter.TempTable(table, TempTable), WindowId: PackageIds.ScriptTempTableToWindowCommandId),
    };

    // The format picked last in Save Selection As (1-based, as the dialog counts).
    private static int s_saveFormat = 1;

    public static void Register(IMenuCommandService commands, AsyncPackage package)
    {
#pragma warning disable VSTHRD010 // menu commands run on the UI thread, and Add checks it before calling these
        foreach (var format in Formats)
        {
            Add(commands, format.Id, () => Run(format, Capture(), Target.Clipboard, null, package));
            if (format.WindowId != 0) Add(commands, format.WindowId, () => Run(format, Capture(), Target.NewWindow, null, package));
        }

        Add(commands, PackageIds.SaveSelectionAsCommandId, () => SaveAs(package));
#pragma warning restore VSTHRD010
    }

    /// <summary>A results grid command, enabled while a results grid has the focus.</summary>
    /// <param name="run">Called on the UI thread, where menu commands run.</param>
    internal static OleMenuCommand Add(IMenuCommandService commands, int id, Action run)
    {
        var command = new OleMenuCommand((_, _) =>
        {
            try
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                run();
            }
            catch (Exception ex)
            {
                Log.Error("The results grid command failed.", ex);
            }
        }, new CommandID(PackageIds.CommandSet, id));
        command.BeforeQueryStatus += (sender, _) =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            ((OleMenuCommand)sender).Enabled = ResultsGridIntegration.FocusedGrid() is not null;
        };
        commands.AddCommand(command);
        return command;
    }

    private static GridSelection? Capture()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var internals = ResultsGridIntegration.Internals;
        var grid = ResultsGridIntegration.FocusedGrid();
        return grid is null || internals is null ? null : GridSelection.Capture(grid, grid.SelectedCells, internals);
    }

    private static void SaveAs(AsyncPackage package)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        // Read before the dialog takes the focus from the grid.
        if (Capture() is not { } selection) return;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save Selection As",
            Filter = string.Join("|", Formats.Select(f => f.Filter)),
            FilterIndex = s_saveFormat,
            FileName = "Results",
            AddExtension = true,
        };
        if (dialog.ShowDialog() != true) return;
        s_saveFormat = dialog.FilterIndex;
        Run(Formats[dialog.FilterIndex - 1], selection, Target.File, dialog.FileName, package);
    }

    /// <param name="path">The file to write, for <see cref="Target.File"/>.</param>
    private static void Run(Format format, GridSelection? selection, Target target, string? path, AsyncPackage package)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var internals = ResultsGridIntegration.Internals;
        if (selection is null || internals is null) return;

        if (!format.HeaderOnly && selection.TableCellCount > CellAggregates.MaxCells)
        {
            Message(package, $"The selection has {selection.TableCellCount.ToString("N0", CultureInfo.InvariantCulture)} cells; Didyma takes up to {CellAggregates.MaxCells.ToString("N0", CultureInfo.InvariantCulture)}. Use SSMS's Save Results As for more.");
            return;
        }

#pragma warning disable VSSDK007 // fire and forget: failures are logged
        _ = package.JoinableTaskFactory.RunAsync(async () =>
        {
            try
            {
                var (text, count) = await Task.Run(() =>
                {
                    var table = format.HeaderOnly ? selection.ReadHeader(internals) : selection.ReadTable(internals);
                    var written = format.Write(table);
                    // With a BOM, so Excel and older editors read the file as UTF-8.
                    if (target == Target.File) File.WriteAllText(path!, written, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
                    return (written, format.HeaderOnly ? table.Columns.Count : table.Rows.Count);
                });
                await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                var what = $"{count.ToString("N0", CultureInfo.InvariantCulture)} {(format.HeaderOnly ? "column(s)" : "row(s)")} as {format.Name}";
                switch (target)
                {
                    case Target.File:
                        Status($"saved {what} to {path}.");
                        break;
                    case Target.NewWindow:
                        OpenInNewWindow(text);
                        Status($"scripted {what} to a new query window.");
                        break;
                    default:
                        SetClipboard(format, text);
                        Status($"copied {what}.");
                        break;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
            {
                // The user can act on these (a control character in XML, the file open in Excel): say why.
                await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                Message(package, ex.Message);
            }
            catch (Exception ex)
            {
                Log.Error($"The selection could not be written as {format.Name}.", ex);
            }
        });
#pragma warning restore VSSDK007
    }

    private static void SetClipboard(Format format, string text)
    {
        if (format.Id != PackageIds.CopyAsHtmlCommandId)
        {
            Clipboard.SetText(text);
            return;
        }

        // Both: Word and Outlook paste the table, a text editor pastes the markup.
        var data = new DataObject();
        data.SetText(text);
        data.SetData(DataFormats.Html, ResultFormatter.ClipboardHtml(text));
        Clipboard.SetDataObject(data, copy: true);
    }

    /// <summary>A new query window, as File › New Query opens it, with <paramref name="text"/> in it.</summary>
    private static void OpenInNewWindow(string text)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        ServiceCache.ScriptFactory.CreateNewBlankScript(ScriptType.Sql);
        if (Package.GetGlobalService(typeof(DTE)) is DTE dte && dte.ActiveDocument?.Selection is TextSelection selection)
        {
            selection.Insert(text, (int)vsInsertFlags.vsInsertFlagsInsertAtStart);
        }
    }

    internal static void Status(string text)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        (Package.GetGlobalService(typeof(SVsStatusbar)) as IVsStatusbar)?.SetText($"{PackageIds.DisplayName}: {text}");
    }

    internal static void Message(IServiceProvider services, string text) =>
        VsShellUtilities.ShowMessageBox(services, text, PackageIds.DisplayName, OLEMSGICON.OLEMSGICON_INFO, OLEMSGBUTTON.OLEMSGBUTTON_OK, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
}
