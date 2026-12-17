using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Language.Intellisense;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Threading;
using Microsoft.VisualStudio.Utilities;
using Didyma.Core.Catalog;
using Didyma.Core.Completion;
using Didyma.Core.Navigation;
using Didyma.Ssms.Catalog;
using Didyma.Ssms.Completion;
using Didyma.Ssms.Options;

namespace Didyma.Ssms.Editor;

[Export(typeof(IAsyncQuickInfoSourceProvider))]
[Name("Didyma quick info")]
[ContentType("SQL")]
[Order]
internal sealed class SqlQuickInfoSourceProvider : IAsyncQuickInfoSourceProvider
{
    public IAsyncQuickInfoSource TryCreateQuickInfoSource(ITextBuffer textBuffer) =>
        textBuffer.Properties.GetOrCreateSingletonProperty(() => new SqlQuickInfoSource(textBuffer));
}

/// <summary>
/// Hovering a table or alias shows its columns and indexes, a column its type, table, description and
/// classification, a built-in function its signature, an @variable its declared type. Only what is
/// already loaded, except a table's indexes, which are waited for a second at most the first time.
/// </summary>
internal sealed class SqlQuickInfoSource : IAsyncQuickInfoSource
{
    private static readonly TimeSpan IndexWait = TimeSpan.FromSeconds(1);

    private readonly ITextBuffer _buffer;

    public SqlQuickInfoSource(ITextBuffer buffer) => _buffer = buffer;

    public async Task<QuickInfoItem?> GetQuickInfoItemAsync(IAsyncQuickInfoSession session, CancellationToken cancellationToken)
    {
        if (!UserSettings.Current.HoverInfo || session.GetTriggerPoint(_buffer.CurrentSnapshot) is not { } point) return null;
        try
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            var connection = ActiveConnection.Capture();

            await TaskScheduler.Default;
            ICatalogSource catalog = connection is null ? EmptyCatalog.Instance : CatalogStore.For(connection);
            var info = SymbolFinder.At(point.Snapshot.GetText(), point.Position, catalog, connection?.Database);
            if (info is null) return null;

            // A table's indexes are read the first time it is shown; a slow server only leaves them out.
            IReadOnlyList<IndexInfo>? indexes = null;
            if (info.Table is { } table && (catalog as ServerCatalog)?.IndexesAsync(table) is { } load &&
                await Task.WhenAny(load, Task.Delay(IndexWait, cancellationToken)) == load)
            {
                indexes = await load;
            }

            // The panels are WPF, so they are built on the UI thread.
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            var panel = Description.For(Candidate(info), indexes);
            if (panel is null) return null;
            var span = point.Snapshot.CreateTrackingSpan(info.Span.Start, info.Span.Length, SpanTrackingMode.EdgeInclusive);
            return new QuickInfoItem(span, panel);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Log.Error("The hover information could not be built.", ex);
            return null;
        }
    }

    /// <summary>Dressed as a completion item, so the hover shows the same panels as the list.</summary>
    private static CompletionCandidate Candidate(SymbolInfo info)
    {
        if (info.Table is { } table) return new CompletionCandidate(table.Name, "", "", CandidateKind.Table, null, table, false, 0);
        if (info.Function is { } function)
        {
            return new CompletionCandidate(function.Name, "", "", CandidateKind.BuiltInFunction, null, null, false, 0,
                Documentation: function.Signature + "\n" + function.Description);
        }

        if (info.Column is { } column && info.ColumnOf is { } owner)
        {
            var flags = (column.PrimaryKey ? " PK" : "") + (column.Identity ? " IDENTITY" : "") + (column.Nullable ? " NULL" : " NOT NULL");
            return new CompletionCandidate($"{owner.Schema}.{owner.Name}.{column.Name}", "", "", CandidateKind.Column, column.Type + flags, null, false, 0, Column: column);
        }

        return new CompletionCandidate(info.Variable ?? "", "", "", CandidateKind.Keyword, info.VariableType, null, false, 0);
    }

    public void Dispose()
    {
    }
}
