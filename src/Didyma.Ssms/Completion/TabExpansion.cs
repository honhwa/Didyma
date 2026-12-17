using System;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Didyma.Core.Completion;
using Didyma.Core.Expansion;
using Didyma.Ssms.Catalog;
using Didyma.Ssms.Options;

namespace Didyma.Ssms.Completion;

/// <summary>The one place the editor asks <see cref="TabExpander"/>: for the Tab key and for the hint shown before it.</summary>
internal static class TabExpansion
{
    /// <summary>What Tab would do at the caret, or null. UI thread; reads only what the catalog has loaded.</summary>
    public static TextEdit? Compute(ITextView view)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            if (!view.Selection.IsEmpty) return null;
            var connection = ActiveConnection.Capture();
            ICatalogSource catalog = connection is null ? EmptyCatalog.Instance : CatalogStore.For(connection);
            return TabExpander.TryExpand(view.TextBuffer.CurrentSnapshot.GetText(), view.Caret.Position.BufferPosition.Position,
                catalog, connection?.Database, SnippetStore.All, UserSettings.Current.TabOptions, SnippetVariables.Current());
        }
        catch (Exception ex)
        {
            Log.Error("Tab expansion failed.", ex);
            return null;
        }
    }

    public static bool Apply(ITextView view, TextEdit edit)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            var after = view.TextBuffer.Replace(new Span(edit.Start, edit.Length), edit.NewText);
            var selection = new SnapshotSpan(after, edit.SelectionStart, edit.SelectionLength);
            view.Selection.Select(selection, isReversed: false);
            view.Caret.MoveTo(selection.End);
            if (edit.Fields is { Count: > 0 } && view is IWpfTextView wpf) SnippetSession.Start(wpf, edit.Fields, edit.Finish);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Applying a Tab expansion failed.", ex);
            return false;
        }
    }
}
