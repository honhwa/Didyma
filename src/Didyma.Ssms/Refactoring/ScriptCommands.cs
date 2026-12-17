using System;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Didyma.Core.Completion;
using Didyma.Core.Navigation;
using Didyma.Core.Refactoring;
using Didyma.Ssms.Catalog;

namespace Didyma.Ssms.Refactoring;

/// <summary>Didyma menu commands that rewrite the selection, or else the whole query window, as one undoable edit.</summary>
internal static class ScriptCommands
{
    public static void AddSemicolons()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (View() is not { } view) return;
        var span = Scope(view);
        var positions = Semicolons.Missing(view.TextSnapshot.GetText()).Where(p => p > span.Start && p <= span.End).ToList();
        if (positions.Count == 0)
        {
            Status("No semicolon is missing.");
            return;
        }

        using (var edit = view.TextBuffer.CreateEdit())
        {
            foreach (var position in positions) edit.Insert(position, ";");
            edit.Apply();
        }
        Status(positions.Count == 1 ? "1 semicolon added." : positions.Count + " semicolons added.");
    }

    public static void ExpandWildcards()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (View() is not { } view) return;
        var span = Scope(view);
        var connection = ActiveConnection.Capture();
        ICatalogSource catalog = connection is null ? EmptyCatalog.Instance : CatalogStore.For(connection);
        var edits = Wildcards.ExpandAll(view.TextSnapshot.GetText(), catalog, connection?.Database)
            .Where(e => e.Start >= span.Start && e.Start + e.Length <= span.End).ToList();
        if (edits.Count == 0)
        {
            Status(connection is null ? "Connect the query window first." : "No * whose columns are known.");
            return;
        }

        using (var edit = view.TextBuffer.CreateEdit())
        {
            foreach (var e in edits) edit.Replace(e.Start, e.Length, e.NewText);
            edit.Apply();
        }
        view.Selection.Clear();
        Status(edits.Count == 1 ? "1 * expanded." : edits.Count + " * expanded.");
    }

    /// <summary>Selects the statement at the caret and runs SSMS's own Format Selection on it.</summary>
    public static void FormatStatement()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (View() is not { } view) return;
        if (StatementSplitter.At(view.TextSnapshot.GetText(), view.Caret.Position.BufferPosition.Position) is not { } statement)
        {
            Status("No statement at the caret.");
            return;
        }
        if (Package.GetGlobalService(typeof(EnvDTE.DTE)) is not EnvDTE.DTE dte) return;

        view.Selection.Select(new SnapshotSpan(view.TextSnapshot, statement.Start, statement.End - statement.Start), isReversed: false);
        try
        {
            dte.ExecuteCommand("Edit.FormatSelection");
        }
        catch (COMException)
        {
            Status("SSMS cannot format this window.");
        }
        catch (ArgumentException)
        {
            Status("SSMS cannot format this window.");
        }
    }

    private static ITextView? View()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (Pocket.EditorTracker.LastFocused is { } view) return view;
        Status("Open a query window first.");
        return null;
    }

    private static SnapshotSpan Scope(ITextView view) => view.Selection.IsEmpty
        ? new SnapshotSpan(view.TextSnapshot, 0, view.TextSnapshot.Length)
        : view.Selection.StreamSelectionSpan.SnapshotSpan;

    private static void Status(string text)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (Package.GetGlobalService(typeof(SVsStatusbar)) is IVsStatusbar bar) bar.SetText("Didyma: " + text);
        Log.Info(text);
    }
}
