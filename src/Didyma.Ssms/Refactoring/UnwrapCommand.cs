using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text;
using Didyma.Core.Refactoring;

namespace Didyma.Ssms.Refactoring;

/// <summary>Didyma › Unwrap sp_executesql: in the selection, or else the whole query window, as one undoable edit.</summary>
internal static class UnwrapCommand
{
    public static void Run()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (Pocket.EditorTracker.LastFocused is not { } view)
        {
            Status("Open a query window first.");
            return;
        }

        var span = view.Selection.IsEmpty
            ? new SnapshotSpan(view.TextSnapshot, 0, view.TextSnapshot.Length)
            : view.Selection.StreamSelectionSpan.SnapshotSpan;
        if (ExecuteSql.Unwrap(span.GetText()) is not { } edit)
        {
            Status("No sp_executesql call found" + (view.Selection.IsEmpty ? "." : " in the selection."));
            return;
        }

        var after = view.TextBuffer.Replace(new Span(span.Start + edit.Start, edit.Length), edit.NewText);
        view.Selection.Clear();
        view.Caret.MoveTo(new SnapshotPoint(after, span.Start + edit.Start));
        Status("sp_executesql unwrapped.");
    }

    private static void Status(string text)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (Package.GetGlobalService(typeof(SVsStatusbar)) is IVsStatusbar bar) bar.SetText("Didyma: " + text);
        Log.Info(text);
    }
}
