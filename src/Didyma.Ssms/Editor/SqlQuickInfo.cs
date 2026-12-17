using System;
using System.ComponentModel.Composition;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Language.Intellisense;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Threading;
using Microsoft.VisualStudio.Utilities;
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
/// Hovering a table or alias shows its columns, a column its type and table, a built-in function
/// its signature, an @variable its declared type. Only what is already loaded: never waits on the server.
/// </summary>
internal sealed class SqlQuickInfoSource : IAsyncQuickInfoSource
{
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

            // The panels are WPF, so they are built on the UI thread.
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            var panel = Description.For(Candidate(info));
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
            return new CompletionCandidate($"{owner.Schema}.{owner.Name}.{column.Name}", "", "", CandidateKind.Column, column.Type + flags, null, false, 0);
        }

        return new CompletionCandidate(info.Variable ?? "", "", "", CandidateKind.Keyword, info.VariableType, null, false, 0);
    }

    public void Dispose()
    {
    }
}
