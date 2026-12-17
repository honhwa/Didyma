using System;
using System.Collections.Immutable;
using System.ComponentModel.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion;
using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion.Data;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Utilities;
using Didyma.Core.Completion;
using Didyma.Core.Matching;

namespace Didyma.Ssms.Completion;

[Export(typeof(IAsyncCompletionItemManagerProvider))]
[Name("Didyma item manager")]
[ContentType("SQL")]
[Order(Before = "default")]
internal sealed class SqlCompletionItemManagerProvider : IAsyncCompletionItemManagerProvider
{
    public IAsyncCompletionItemManager GetOrCreate(ITextView textView) =>
        textView.Properties.GetOrCreateSingletonProperty(() => new SqlCompletionItemManager());
}

/// <summary>
/// Filters and ranks with <see cref="NameMatcher"/>, so initials ("WWIS") rank above mere
/// substrings, and keeps the engine's order (JOIN clauses first, columns in table order) among
/// equally good matches.
/// </summary>
internal sealed class SqlCompletionItemManager : IAsyncCompletionItemManager
{
    public Task<ImmutableArray<CompletionItem>> SortCompletionListAsync(IAsyncCompletionSession session,
        AsyncCompletionSessionInitialDataSnapshot data, CancellationToken token) =>
        Task.FromResult(data.InitialItemList.OrderBy(i => i.SortText, StringComparer.Ordinal).ToImmutableArray());

    public Task<FilteredCompletionModel> UpdateCompletionListAsync(IAsyncCompletionSession session,
        AsyncCompletionSessionDataSnapshot data, CancellationToken token)
    {
        var typed = session.ApplicableToSpan.GetText(data.Snapshot) ?? "";
        // Variables are matched without their @ signs: "@tot" finds @Total, "@@ro" finds @@ROWCOUNT.
        typed = typed.TrimStart('[', '"', '@').TrimEnd(']', '"');

        // The filter buttons under the list: the session hands back their state once it has them.
        var filters = data.SelectedFilters.IsDefaultOrEmpty
            ? data.InitialSortedItemList.SelectMany(i => i.Filters).Distinct().Select(f => new CompletionFilterWithState(f, isAvailable: true)).ToImmutableArray()
            : data.SelectedFilters;
        var active = filters.Where(f => f.IsSelected).Select(f => f.Filter).ToList();

        var ranked = data.InitialSortedItemList
            .Where(item => active.Count == 0 || item.Filters.Any(active.Contains))
            .Select((item, index) => (Item: item, Index: index, Score: IsLoading(item) ? 1 : NameMatcher.Score(typed, item.FilterText)))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => IsLoading(x.Item) ? int.MinValue : x.Score)
            .ThenBy(x => x.Index)
            .ToList();

        if (active.Count == 0 && (ranked.Count == 0 || ranked.All(x => IsLoading(x.Item)) && typed.Length > 0 && data.InitialSortedItemList.Count > 1))
        {
            // Nothing matches: close, so Enter or Tab cannot accept an unrelated item.
            session.Dismiss();
            return Task.FromResult(new FilteredCompletionModel(ImmutableArray<CompletionItemWithHighlight>.Empty, 0));
        }

        // Matched letters are highlighted by the presenter, only for the rows it shows.
        var items = ranked.Select(x => new CompletionItemWithHighlight(x.Item)).ToImmutableArray();
        var selected = Math.Max(0, ranked.FindIndex(x => !IsLoading(x.Item)));

        // Where a statement begins, one typed letter only suggests: Enter still makes a new line.
        var statementList = ranked.Count > 0 && IsStatementItem(ranked[selected].Item);
        var hint = statementList && typed.Length < 2 ? UpdateSelectionHint.SoftSelected : UpdateSelectionHint.Selected;
        return Task.FromResult(new FilteredCompletionModel(items, selected, filters, hint, centerSelection: true, uniqueItem: null));
    }

    private static bool IsStatementItem(CompletionItem item) =>
        item.Properties.TryGetProperty(SqlCompletionSource.CandidateKey, out CompletionCandidate candidate) &&
        candidate.Kind is CandidateKind.Snippet or CandidateKind.Keyword;

    private static bool IsLoading(CompletionItem item) =>
        item.Properties.TryGetProperty(SqlCompletionSource.CandidateKey, out CompletionCandidate candidate) &&
        candidate.Kind == CandidateKind.Loading;
}
