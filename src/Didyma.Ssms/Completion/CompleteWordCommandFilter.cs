using System;
using System.ComponentModel.Composition;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion;
using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion.Data;
using Microsoft.VisualStudio.OLE.Interop;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.TextManager.Interop;
using Microsoft.VisualStudio.Utilities;
using Didyma.Core.Expansion;
using Didyma.Ssms.Catalog;
using Didyma.Ssms.Options;

namespace Didyma.Ssms.Completion;

[Export(typeof(IVsTextViewCreationListener))]
[ContentType("SQL")]
[TextViewRole(PredefinedTextViewRoles.Editable)]
[Name("Didyma complete word")]
internal sealed class CompleteWordCommandFilterProvider : IVsTextViewCreationListener
{
    [Import]
    internal IVsEditorAdaptersFactoryService Adapters { get; set; } = null!;

    [Import]
    internal IAsyncCompletionBroker Broker { get; set; } = null!;

    public void VsTextViewCreated(IVsTextView textViewAdapter)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var view = Adapters.GetWpfTextView(textViewAdapter);
        if (view is null) return;
        var filter = new CompleteWordCommandFilter(view, Broker);
        textViewAdapter.AddCommandFilter(filter, out filter.Next);
    }
}

/// <summary>
/// Ctrl+Space (Edit.CompleteWord / ListMembers) opens our list, and Tab expands * and INSERT INTO.
/// SSMS's own language service sits earlier in the command chain and would otherwise answer
/// these commands itself.
/// </summary>
internal sealed class CompleteWordCommandFilter : IOleCommandTarget
{
    private static readonly System.Text.RegularExpressions.Regex AfterTableKeyword =
        new(@"\b(from|join|use|into|update|apply|using|exec|execute)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>Edit.ShowClipboardHistory, the shell's own Ctrl+Shift+V, read from SSMS 22's command table.</summary>
    private static readonly Guid ShowClipboardHistory = new("160961B3-909D-4B28-9353-A1BEF587B4A6");
    private const uint ShowClipboardHistoryId = 33;

    private readonly IWpfTextView _view;
    private readonly IAsyncCompletionBroker _broker;
    internal IOleCommandTarget? Next;

    public CompleteWordCommandFilter(IWpfTextView view, IAsyncCompletionBroker broker)
    {
        _view = view;
        _broker = broker;
    }

    public int QueryStatus(ref Guid pguidCmdGroup, uint cCmds, OLECMD[] prgCmds, IntPtr pCmdText)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return Next?.QueryStatus(ref pguidCmdGroup, cCmds, prgCmds, pCmdText) ?? (int)Constants.OLECMDERR_E_NOTSUPPORTED;
    }

    public int Exec(ref Guid pguidCmdGroup, uint nCmdID, uint nCmdexecopt, IntPtr pvaIn, IntPtr pvaOut)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        // A snippet's fields: Tab and Shift+Tab move between them, Enter finishes, Esc leaves them.
        if (pguidCmdGroup == VSConstants.VSStd2K && SnippetSession.For(_view) is { } session && !_broker.IsCompletionActive(_view))
        {
            switch ((VSConstants.VSStd2KCmdID)nCmdID)
            {
                case VSConstants.VSStd2KCmdID.TAB:
                    session.Next();
                    return VSConstants.S_OK;
                case VSConstants.VSStd2KCmdID.BACKTAB:
                    session.Previous();
                    return VSConstants.S_OK;
                case VSConstants.VSStd2KCmdID.RETURN:
                    session.End();
                    return VSConstants.S_OK;
                case VSConstants.VSStd2KCmdID.CANCEL:
                    session.End(moveCaret: false);
                    return VSConstants.S_OK;
            }
        }

        if (pguidCmdGroup == VSConstants.VSStd2K &&
            (((VSConstants.VSStd2KCmdID)nCmdID is VSConstants.VSStd2KCmdID.COMPLETEWORD or VSConstants.VSStd2KCmdID.SHOWMEMBERLIST or VSConstants.VSStd2KCmdID.AUTOCOMPLETE && TryOpen()) ||
             ((VSConstants.VSStd2KCmdID)nCmdID == VSConstants.VSStd2KCmdID.TAB && TryExpand())))
        {
            return VSConstants.S_OK;
        }

        // Ctrl+Shift+V opens the Pocket: Edit.ShowClipboardHistory in the SSMS 22 shell, Edit.CycleClipboardRing in older ones.
        if ((pguidCmdGroup == ShowClipboardHistory && nCmdID == ShowClipboardHistoryId) ||
            (pguidCmdGroup == VSConstants.GUID_VSStandardCommandSet97 && nCmdID == (uint)VSConstants.VSStd97CmdID.PasteNextTBXCBItem))
        {
            Pocket.PocketWindow.Toggle(_view);
            return VSConstants.S_OK;
        }

        return Next?.Exec(ref pguidCmdGroup, nCmdID, nCmdexecopt, pvaIn, pvaOut) ?? (int)Constants.OLECMDERR_E_NOTSUPPORTED;
    }

    /// <summary>Tab with no list open: expand *, INSERT INTO or a snippet. Anything else types an ordinary tab.</summary>
    private bool TryExpand()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (_broker.IsCompletionActive(_view)) return false;
        var edit = TabExpansion.Compute(_view);
        return edit is null ? AlterTemplate.TryStart(_view) : TabExpansion.Apply(_view, edit);
    }

    private bool TryOpen()
    {
        try
        {
            // Our list is off: SSMS answers Ctrl+Space with its own.
            if (!UserSettings.Current.Completion) return false;

            // Our list is already open: keep it rather than letting SSMS open its own over it.
            if (_broker.IsCompletionActive(_view)) return true;

            // Ctrl+Space straight after FROM, JOIN or USE means "the list after it": add the space it needs.
            var caret = _view.Caret.Position.BufferPosition;
            var line = caret.GetContainingLine();
            if (AfterTableKeyword.IsMatch(caret.Snapshot.GetText(line.Start, caret - line.Start)))
            {
                _view.TextBuffer.Insert(caret, " ");
            }

            var point = _view.Caret.Position.BufferPosition;
            var trigger = new CompletionTrigger(CompletionTriggerReason.Invoke, point.Snapshot);
            var session = _broker.TriggerCompletion(_view, trigger, point, default);
            if (session is null) return false;
            session.OpenOrUpdate(trigger, point, default);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Ctrl+Space could not open the list.", ex);
            return false;
        }
    }
}
