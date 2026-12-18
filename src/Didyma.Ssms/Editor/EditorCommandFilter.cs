using System;
using System.ComponentModel.Composition;
using System.Linq;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.OLE.Interop;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.TextManager.Interop;
using Microsoft.VisualStudio.Utilities;
using Didyma.Core.Navigation;
using Didyma.Core.Refactoring;

namespace Didyma.Ssms.Editor;

[Export(typeof(IVsTextViewCreationListener))]
[ContentType("SQL")]
[TextViewRole(PredefinedTextViewRoles.Editable)]
[Name("Didyma editor commands")]
internal sealed class EditorCommandFilterProvider : IVsTextViewCreationListener
{
    [Import]
    internal IVsEditorAdaptersFactoryService Adapters { get; set; } = null!;

    public void VsTextViewCreated(IVsTextView textViewAdapter)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var view = Adapters.GetWpfTextView(textViewAdapter);
        if (view is null) return;
        var filter = new EditorCommandFilter(view);
        textViewAdapter.AddCommandFilter(filter, out filter.Next);
    }
}

/// <summary>
/// The Didyma > Navigate commands. They are answered here, in the query window's own command
/// chain, so they act on the window they are pressed in and on nothing else. Edit.GotoBrace
/// (Ctrl+]) also jumps between BEGIN and END when the caret is on one, and F2 (View.EditLabel,
/// which a query window has no other use for) renames the alias or @variable at the caret.
/// </summary>
internal sealed class EditorCommandFilter : IOleCommandTarget
{
    private readonly IWpfTextView _view;
    internal IOleCommandTarget? Next;

    public EditorCommandFilter(IWpfTextView view) => _view = view;

    public int QueryStatus(ref Guid pguidCmdGroup, uint cCmds, OLECMD[] prgCmds, IntPtr pCmdText)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (pguidCmdGroup == PackageIds.CommandSet && IsOurs(prgCmds[0].cmdID))
        {
            prgCmds[0].cmdf = (uint)(OLECMDF.OLECMDF_SUPPORTED | OLECMDF.OLECMDF_ENABLED);
            return VSConstants.S_OK;
        }

        // Enabled, or the shell would not hand F2 to the query window at all.
        if (IsEditLabel(pguidCmdGroup, prgCmds[0].cmdID))
        {
            prgCmds[0].cmdf = (uint)(OLECMDF.OLECMDF_SUPPORTED | OLECMDF.OLECMDF_ENABLED);
            return VSConstants.S_OK;
        }

        return Next?.QueryStatus(ref pguidCmdGroup, cCmds, prgCmds, pCmdText) ?? (int)Constants.OLECMDERR_E_NOTSUPPORTED;
    }

    public int Exec(ref Guid pguidCmdGroup, uint nCmdID, uint nCmdexecopt, IntPtr pvaIn, IntPtr pvaOut)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            if (pguidCmdGroup == PackageIds.CommandSet && IsOurs(nCmdID))
            {
                Run((int)nCmdID);
                return VSConstants.S_OK;
            }

            if (pguidCmdGroup == VSConstants.VSStd2K && nCmdID == (uint)VSConstants.VSStd2KCmdID.GOTOBRACE && JumpToPartner())
            {
                return VSConstants.S_OK;
            }

            if (IsEditLabel(pguidCmdGroup, nCmdID) && Rename())
            {
                return VSConstants.S_OK;
            }
        }
        catch (Exception ex)
        {
            Log.Error("The editor command failed.", ex);
            return VSConstants.S_OK;
        }

        return Next?.Exec(ref pguidCmdGroup, nCmdID, nCmdexecopt, pvaIn, pvaOut) ?? (int)Constants.OLECMDERR_E_NOTSUPPORTED;
    }

    private static bool IsOurs(uint id) =>
        id is >= PackageIds.JumpToMatchingKeywordCommandId and <= PackageIds.ExecuteToCaretCommandId;

    private static bool IsEditLabel(Guid group, uint id) =>
        group == VSConstants.GUID_VSStandardCommandSet97 && id == (uint)VSConstants.VSStd97CmdID.EditLabel;

    private void Run(int id)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        switch (id)
        {
            case PackageIds.JumpToMatchingKeywordCommandId:
                // In an INSERT, a column and its value are partners too (not for Ctrl+], which stays on parentheses).
                if (JumpToPartner()) break;
                if (InsertPairs.PartnerOf(_view.TextSnapshot.GetText(), Caret) is { } value) MoveTo(value);
                else Status("Put the caret on BEGIN, END or CASE, or on an INSERT column or value, to jump to its partner.");
                break;
            case PackageIds.SelectStatementCommandId:
                if (StatementAtCaret() is { } statement) Select(statement);
                break;
            case PackageIds.PreviousStatementCommandId:
                MoveTo(StatementSplitter.Previous(_view.TextSnapshot.GetText(), Caret));
                break;
            case PackageIds.NextStatementCommandId:
                MoveTo(StatementSplitter.Next(_view.TextSnapshot.GetText(), Caret));
                break;
            case PackageIds.ExecuteStatementCommandId:
                if (StatementAtCaret() is { } current) Execute(_view, new Span(current.Start, current.End - current.Start));
                break;
            case PackageIds.ExecuteToCaretCommandId:
                // From the top down to the end of the statement at the caret, or to the caret between statements.
                Execute(_view, Span.FromBounds(0, StatementSplitter.At(_view.TextSnapshot.GetText(), Caret)?.End ?? Caret));
                break;
            case PackageIds.RenameCommandId:
                if (!Rename()) Status("Put the caret on a table alias or an @variable to rename it.");
                break;
        }
    }

    private int Caret => _view.Caret.Position.BufferPosition.Position;

    private bool JumpToPartner()
    {
        if (KeywordPairs.At(_view.TextSnapshot.GetText(), Caret) is not { } pair) return false;
        MoveTo(pair.PartnerOf(Caret));
        return true;
    }

    private void MoveTo(int? position)
    {
        if (position is null) return;
        var point = new SnapshotPoint(_view.TextSnapshot, position.Value);
        _view.Selection.Clear();
        _view.Caret.MoveTo(point);
        _view.ViewScroller.EnsureSpanVisible(new SnapshotSpan(point, 0));
    }

    private SqlStatement? StatementAtCaret()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var statement = StatementSplitter.At(_view.TextSnapshot.GetText(), Caret);
        if (statement is null) Status("No statement at the caret.");
        return statement;
    }

    private void Select(SqlStatement statement) => Select(_view, new Span(statement.Start, statement.End - statement.Start));

    private static void Select(IWpfTextView view, Span text)
    {
        var span = new SnapshotSpan(view.TextSnapshot, text);
        view.Selection.Select(span, isReversed: false);
        view.Caret.MoveTo(span.End);
        view.ViewScroller.EnsureSpanVisible(span);
    }

    /// <summary>Selects the text, runs it as SSMS runs a selection, then puts the caret and selection back.</summary>
    internal static void Execute(IWpfTextView view, Span text)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (text.IsEmpty) return;
        if (Package.GetGlobalService(typeof(EnvDTE.DTE)) is not EnvDTE.DTE dte) return;

        var anchor = view.Selection.AnchorPoint;
        var active = view.Selection.ActivePoint;
        var empty = view.Selection.IsEmpty;
        var caret = view.Caret.Position.VirtualBufferPosition;
        Select(view, text);
        try
        {
            dte.ExecuteCommand("Query.Execute");
        }
        finally
        {
            // Put back once SSMS is idle again: even if it reads the selection after its command
            // returns, it still sees the statement, never the whole script.
            _ = ThreadHelper.JoinableTaskFactory.StartOnIdle(() =>
            {
                if (view.IsClosed || anchor.Position.Snapshot != view.TextSnapshot) return;
                if (empty) view.Selection.Clear();
                else view.Selection.Select(anchor, active);
                view.Caret.MoveTo(empty ? caret : active);
            });
        }
    }

    /// <summary>Asks for the new name of the alias or @variable at the caret and rewrites every use in one undo step.</summary>
    private bool Rename()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var snapshot = _view.TextSnapshot;
        if (Renamer.At(snapshot.GetText(), Caret) is not { } target) return false;

        var first = target.Spans[0];
        var title = $"Rename {(target.IsVariable ? "variable" : "alias")} {target.Name} ({target.Spans.Count} places)";
        var name = RenamePrompt.Ask(_view, snapshot.GetText(first.Start, first.Length), title);
        if (name is null || name.Length == 0 || _view.TextSnapshot != snapshot) return true;
        if (target.IsVariable && !name.StartsWith("@", StringComparison.Ordinal)) name = "@" + name;
        if (name.Any(char.IsWhiteSpace) && !(name.StartsWith("[", StringComparison.Ordinal) || name.StartsWith("\"", StringComparison.Ordinal)))
        {
            Status("A name with spaces needs [brackets].");
            return true;
        }

        using var edit = _view.TextBuffer.CreateEdit();
        foreach (var span in target.Spans) edit.Replace(span.Start, span.Length, name);
        edit.Apply();
        return true;
    }

    private static void Status(string text)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        (Package.GetGlobalService(typeof(Microsoft.VisualStudio.Shell.Interop.SVsStatusbar)) as Microsoft.VisualStudio.Shell.Interop.IVsStatusbar)?.SetText(text);
    }
}
