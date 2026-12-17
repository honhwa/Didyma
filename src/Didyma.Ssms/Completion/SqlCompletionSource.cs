using System;
using System.Collections.Immutable;
using System.ComponentModel.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Core.Imaging;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion;
using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion.Data;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Adornments;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Utilities;
using Didyma.Core.Completion;
using Didyma.Core.Parsing;
using Didyma.Ssms.Catalog;
using Didyma.Ssms.Options;

namespace Didyma.Ssms.Completion;

[Export(typeof(IAsyncCompletionSourceProvider))]
[Name("Didyma completion")]
[ContentType("SQL")]
[Order(Before = "default")]
internal sealed class SqlCompletionSourceProvider : IAsyncCompletionSourceProvider
{
    [Import]
    internal IAsyncCompletionBroker Broker { get; set; } = null!;

    public IAsyncCompletionSource GetOrCreate(ITextView textView) =>
        textView.Properties.GetOrCreateSingletonProperty(() => new SqlCompletionSource(textView, Broker));
}

/// <summary>
/// Opens the list where a name belongs and fills it from <see cref="CompletionEngine"/>. The
/// connection is read on the UI thread when the session starts; everything else runs on a
/// background thread. Any failure ends the session quietly: completion must never break typing.
/// </summary>
internal sealed class SqlCompletionSource : IAsyncCompletionSource
{
    internal static readonly object CandidateKey = typeof(CompletionCandidate);

    private readonly ITextView _view;
    private readonly IAsyncCompletionBroker _broker;
    private ConnectionSnapshot? _connection;
    private bool _invoked;

    public SqlCompletionSource(ITextView view, IAsyncCompletionBroker broker)
    {
        _view = view;
        _broker = broker;
    }

    public CompletionStartData InitializeCompletion(CompletionTrigger trigger, SnapshotPoint triggerLocation, CancellationToken token)
    {
        try
        {
            var settings = UserSettings.Current;
            if (!settings.Completion || trigger.Reason is CompletionTriggerReason.Backspace or CompletionTriggerReason.Deletion)
            {
                return CompletionStartData.DoesNotParticipateInCompletion;
            }

            var typed = trigger.Reason == CompletionTriggerReason.Insertion ? trigger.Character : '\0';
            // A quote opens the list only where the analyzer finds a value list in it: SERVERPROPERTY('.
            if (typed != '\0' && !(char.IsLetterOrDigit(typed) || typed is '_' or '.' or ' ' or '[' or '#' or '(' or '@' or '\''))
            {
                return CompletionStartData.DoesNotParticipateInCompletion;
            }

            var invoked = trigger.Reason is CompletionTriggerReason.Invoke or CompletionTriggerReason.InvokeAndCommitIfUnique;
            var text = triggerLocation.Snapshot.GetText();
            var context = ContextAnalyzer.Analyze(text, triggerLocation.Position);

            // Where a statement begins (a word at the start of a line, or anywhere on Ctrl+Space):
            // snippets and statement keywords.
            var statement = context.Clause == ClauseKind.None && context.Qualifiers.Count == 0 &&
                            (invoked || (settings.LineStartSnippets && char.IsLetter(typed) && AtLineStart(text, context.ReplaceStart)));
            if (context.InsideStringOrComment ||
                (context.Clause == ClauseKind.None && !statement) ||
                (typed == ' ' && !(settings.OpenOnSpace && OpensOnSpace(context))) ||
                (typed == '.' && context.Qualifiers.Count == 0) ||
                (typed == '(' && context.Clause is not (ClauseKind.TableHint or ClauseKind.QueryHint))) // "WITH (" and "OPTION (" list their hints at once
            {
                return CompletionStartData.DoesNotParticipateInCompletion;
            }

            ThreadHelper.ThrowIfNotOnUIThread();
            _invoked = invoked;
            _connection = ActiveConnection.Capture();
            // Without a connection: snippets, keywords, hints, functions and types still work.
            if (_connection is null && !statement && context.Clause is not (ClauseKind.TableHint or ClauseKind.QueryHint or ClauseKind.AfterTable or ClauseKind.Column or ClauseKind.DataType or ClauseKind.Variable or ClauseKind.Procedure or ClauseKind.ValueList))
            {
                return CompletionStartData.DoesNotParticipateInCompletion;
            }

            // Where a name of the catalog belongs, our list replaces SSMS's own one instead of being
            // merged into it; in expressions SSMS's functions, variables and keywords stay alongside.
            var participation = context.Clause == ClauseKind.Column
                ? CompletionParticipation.ProvidesItems
                : CompletionParticipation.ExclusivelyProvidesItems;
            return new CompletionStartData(participation,
                new SnapshotSpan(triggerLocation.Snapshot, context.ReplaceStart, context.ReplaceLength));
        }
        catch (Exception ex)
        {
            Log.Error("Completion could not start.", ex);
            return CompletionStartData.DoesNotParticipateInCompletion;
        }
    }

    /// <summary>Replaces a list that showed "Loading" with a full one, if the user is still looking at it.</summary>
    private async Task ReopenWhenLoadedAsync(IAsyncCompletionSession session, ServerCatalog catalog)
    {
        try
        {
            await catalog.WaitForPendingAsync(TimeSpan.FromSeconds(20), CancellationToken.None);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (session.IsDismissed) return;
            session.Dismiss();
            var point = _view.Caret.Position.BufferPosition;
            var trigger = new CompletionTrigger(CompletionTriggerReason.Invoke, point.Snapshot);
            _broker.TriggerCompletion(_view, trigger, point, CancellationToken.None)?.OpenOrUpdate(trigger, point, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Log.Error("The list could not be refreshed after loading.", ex);
        }
    }

    private static bool AtLineStart(string text, int position)
    {
        for (var i = position - 1; i >= 0 && text[i] != '\n'; i--)
        {
            if (!char.IsWhiteSpace(text[i])) return false;
        }

        return true;
    }

    /// <summary>A space opens the list only straight after FROM, JOIN, USE, DBCC and the like, never mid-expression.</summary>
    private static bool OpensOnSpace(CaretContext context) =>
        context.Prefix.Length == 0 && context.Qualifiers.Count == 0 &&
        context.Clause is ClauseKind.TableSource or ClauseKind.Join or ClauseKind.Database or ClauseKind.Procedure or ClauseKind.ValueList;

    public async Task<CompletionContext> GetCompletionContextAsync(IAsyncCompletionSession session, CompletionTrigger trigger,
        SnapshotPoint triggerLocation, SnapshotSpan applicableToSpan, CancellationToken token)
    {
        var connection = _connection;
        var invoked = _invoked;
        try
        {
            await TaskScheduler.Default;
            var text = triggerLocation.Snapshot.GetText();
            var snippets = SnippetStore.All;
            var options = UserSettings.Current.CompletionOptions;
            if (connection is null)
            {
                // No connection: snippets and keywords still work.
                var offline = CompletionEngine.Complete(text, triggerLocation.Position, EmptyCatalog.Instance, null, snippets, invoked, options);
                return new CompletionContext(offline.Items.Select(ToItem).ToImmutableArray());
            }

            var catalog = CatalogStore.For(connection);
            var list = CompletionEngine.Complete(text, triggerLocation.Position, catalog, connection.Database, snippets, invoked, options);

            // Something is still being read: wait a blink for it, then show what there is and
            // reopen the list by itself once the rest is in. The list never waits for the server.
            if (list.Items.Any(i => i.Kind == CandidateKind.Loading))
            {
                await catalog.WaitForPendingAsync(TimeSpan.FromMilliseconds(250), token);
                list = CompletionEngine.Complete(text, triggerLocation.Position, catalog, connection.Database, snippets, invoked, options);
                if (list.Items.Any(i => i.Kind == CandidateKind.Loading))
                {
                    _ = ReopenWhenLoadedAsync(session, catalog);
                }
            }

            return new CompletionContext(list.Items.Select(ToItem).ToImmutableArray());
        }
        catch (OperationCanceledException)
        {
            return CompletionContext.Empty;
        }
        catch (Exception ex)
        {
            Log.Error("Completion list could not be built.", ex);
            return CompletionContext.Empty;
        }
    }

    public async Task<object?> GetDescriptionAsync(IAsyncCompletionSession session, CompletionItem item, CancellationToken token)
    {
        if (!item.Properties.TryGetProperty(CandidateKey, out CompletionCandidate candidate)) return null;
        try
        {
            // The panel is WPF, so it is built on the UI thread.
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            return Description.For(candidate);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Log.Error("The item description could not be built.", ex);
            return null;
        }
    }

    // The buttons under the list: click one to show only that kind.
    private static readonly CompletionFilter TablesFilter = new("Tables and views", "T", Image(KnownMonikers.Table));
    private static readonly CompletionFilter JoinsFilter = new("Joins", "J", Image(KnownMonikers.Link));
    private static readonly CompletionFilter ColumnsFilter = new("Columns", "C", Image(KnownMonikers.DatabaseColumn));
    private static readonly CompletionFilter DatabasesFilter = new("Databases, schemas and linked servers", "D", Image(KnownMonikers.Database));
    private static readonly CompletionFilter SnippetsFilter = new("Snippets", "S", Image(KnownMonikers.Snippet));
    private static readonly CompletionFilter FunctionsFilter = new("Functions", "F", Image(KnownMonikers.MethodPublic));

    private static ImmutableArray<CompletionFilter> FiltersOf(CandidateKind kind) => kind switch
    {
        CandidateKind.Table or CandidateKind.View or CandidateKind.Synonym or CandidateKind.Function => ImmutableArray.Create(TablesFilter),
        CandidateKind.Join => ImmutableArray.Create(JoinsFilter),
        CandidateKind.Column or CandidateKind.Alias or CandidateKind.Variable => ImmutableArray.Create(ColumnsFilter),
        CandidateKind.Database or CandidateKind.LinkedServer or CandidateKind.Schema => ImmutableArray.Create(DatabasesFilter),
        CandidateKind.Snippet => ImmutableArray.Create(SnippetsFilter),
        CandidateKind.BuiltInFunction => ImmutableArray.Create(FunctionsFilter),
        _ => ImmutableArray<CompletionFilter>.Empty,
    };

    private static ImageElement Image(Microsoft.VisualStudio.Imaging.Interop.ImageMoniker moniker) => new(moniker.ToImageId());

    private CompletionItem ToItem(CompletionCandidate candidate)
    {
        var item = new CompletionItem(
            displayText: candidate.DisplayText,
            source: this,
            icon: Icon(candidate.Kind),
            filters: FiltersOf(candidate.Kind),
            suffix: candidate.Detail ?? "",
            insertText: candidate.InsertText,
            sortText: candidate.Priority.ToString("D10") + candidate.DisplayText,
            filterText: candidate.FilterText,
            attributeIcons: ImmutableArray<ImageElement>.Empty);
        item.Properties.AddProperty(CandidateKey, candidate);
        return item;
    }

    private static ImageElement Icon(CandidateKind kind) => new((kind switch
    {
        CandidateKind.Join => KnownMonikers.Link,
        CandidateKind.Alias => KnownMonikers.Reference,
        CandidateKind.View => KnownMonikers.View,
        CandidateKind.Synonym => KnownMonikers.Reference,
        CandidateKind.Function => KnownMonikers.TableFunction,
        CandidateKind.Procedure => KnownMonikers.StoredProcedure,
        CandidateKind.Column => KnownMonikers.DatabaseColumn,
        CandidateKind.Database => KnownMonikers.Database,
        CandidateKind.LinkedServer => KnownMonikers.LinkedServer,
        CandidateKind.Schema => KnownMonikers.Namespace,
        CandidateKind.Loading => KnownMonikers.StatusRunning,
        CandidateKind.Snippet => KnownMonikers.Snippet,
        CandidateKind.Keyword => KnownMonikers.IntellisenseKeyword,
        CandidateKind.Hint => KnownMonikers.Lock,
        CandidateKind.BuiltInFunction => KnownMonikers.MethodPublic,
        CandidateKind.DatePart or CandidateKind.Value => KnownMonikers.EnumerationItemPublic,
        CandidateKind.DataType => KnownMonikers.ValueTypePublic,
        CandidateKind.Variable => KnownMonikers.LocalVariable,
        _ => KnownMonikers.Table,
    }).ToImageId());
}
