using System;
using System.Collections.Generic;
using System.Linq;
using System.ComponentModel.Composition;
using System.Threading;
using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion;
using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion.Data;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Utilities;
using Didyma.Core.Completion;

namespace Didyma.Ssms.Completion;

[Export(typeof(IAsyncCompletionCommitManagerProvider))]
[Name("Didyma commit manager")]
[ContentType("SQL")]
[Order(Before = "default")]
internal sealed class SqlCompletionCommitManagerProvider : IAsyncCompletionCommitManagerProvider
{
    [Import]
    internal IAsyncCompletionBroker Broker { get; set; } = null!;

    public IAsyncCompletionCommitManager GetOrCreate(ITextView textView) =>
        textView.Properties.GetOrCreateSingletonProperty(() => new SqlCompletionCommitManager(textView, Broker));
}

/// <summary>
/// Tab and Enter commit; Space never does, so finishing a word cannot swap it for a list item.
/// The commit is done here so the key itself is not typed after it, and so a container
/// ("WideWorldImportersSales.") reopens the list on its members.
/// </summary>
internal sealed class SqlCompletionCommitManager : IAsyncCompletionCommitManager
{
    private static readonly char[] CommitChars = { '\t', '\n', '\r' };

    private readonly ITextView _view;
    private readonly IAsyncCompletionBroker _broker;

    public SqlCompletionCommitManager(ITextView view, IAsyncCompletionBroker broker)
    {
        _view = view;
        _broker = broker;
    }

    public IEnumerable<char> PotentialCommitCharacters => CommitChars;

    /// <summary>
    /// Enter is a new line, not a commit, when the selection is only a suggestion (soft) or when the
    /// word typed already is the keyword selected: END, GO and BEGIN followed by Enter stay as typed.
    /// </summary>
    public bool ShouldCommitCompletion(IAsyncCompletionSession session, SnapshotPoint location, char typedChar, CancellationToken token)
    {
        if (Array.IndexOf(CommitChars, typedChar) < 0) return false;
        if (typedChar is not ('\n' or '\r')) return true;
        try
        {
            var computed = session.GetComputedItems(token);
            if (computed.UsesSoftSelection) return false;
            if (computed.SelectedItem?.Properties.TryGetProperty(SqlCompletionSource.CandidateKey, out CompletionCandidate candidate) == true &&
                candidate.Kind == CandidateKind.Keyword)
            {
                var typed = session.ApplicableToSpan.GetText(location.Snapshot) ?? "";
                return !string.Equals(typed.Trim(), candidate.DisplayText, StringComparison.OrdinalIgnoreCase);
            }
        }
        catch
        {
            // Unknown state: commit, as Enter always did.
        }

        return true;
    }

    public CommitResult TryCommit(IAsyncCompletionSession session, ITextBuffer buffer, CompletionItem item, char typedChar, CancellationToken token)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (!item.Properties.TryGetProperty(SqlCompletionSource.CandidateKey, out CompletionCandidate candidate))
        {
            return CommitResult.Unhandled;
        }

        try
        {
            var span = session.ApplicableToSpan.GetSpan(buffer.CurrentSnapshot);
            var insert = candidate.InsertText;
            var caretOffset = insert.Length;
            IReadOnlyList<Didyma.Core.Snippets.SnippetField>? fields = null;
            if (candidate.Snippet is { } snippet)
            {
                // A snippet keeps the line's indent and lands the caret on its $cursor$, or first on its fields.
                var (indent, newline) = Didyma.Core.Expansion.TabExpander.LayoutAt(span.Snapshot.GetText(), span.Start.Position);
                var rendered = snippet.RenderFields(indent, newline, SnippetVariables.Current());
                (insert, caretOffset, fields) = (rendered.Text, rendered.Cursor, rendered.Fields);
            }

            var snapshot = buffer.Replace(span, insert);
            _view.Caret.MoveTo(new SnapshotPoint(snapshot, span.Start.Position + caretOffset));
            if (fields is { Count: > 0 } && _view is IWpfTextView wpf)
            {
                var start = span.Start.Position;
                SnippetSession.Start(wpf, fields.Select(f => f with { Start = start + f.Start }).ToList(), start + caretOffset);
            }

            if (candidate.Retrigger)
            {
                // After this session closes, open the list on the container's members.
#pragma warning disable VSSDK007 // fire and forget on the UI thread; nothing to wait for
                _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
                {
                    await System.Threading.Tasks.Task.Yield();
                    var point = _view.Caret.Position.BufferPosition;
                    var trigger = new CompletionTrigger(CompletionTriggerReason.Invoke, point.Snapshot);
                    _broker.TriggerCompletion(_view, trigger, point, CancellationToken.None)?.OpenOrUpdate(trigger, point, CancellationToken.None);
                });
#pragma warning restore VSSDK007
            }

            return new CommitResult(isHandled: true, CommitBehavior.SuppressFurtherTypeCharCommandHandlers);
        }
        catch (Exception ex)
        {
            Log.Error("Committing a completion failed.", ex);
            return CommitResult.Unhandled;
        }
    }
}
