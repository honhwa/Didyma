using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Didyma.Core.Catalog;
using Didyma.Core.Safety;
using Didyma.Core.Search;

namespace Didyma.Core.Assistant;

/// <summary>Where <see cref="IAssistantHost.WriteSqlAsync"/> puts the SQL.</summary>
public enum WriteMode
{
    /// <summary>A new statement after the statement at the caret.</summary>
    Insert,

    /// <summary>In place of the statement at the caret.</summary>
    ReplaceStatement,

    /// <summary>In place of the selected text.</summary>
    ReplaceSelection,

    /// <summary>In place of the window's whole text; empty SQL clears the window.</summary>
    ReplaceAll,
}

/// <summary>The active query window as the assistant sees it.</summary>
/// <param name="WindowId">Identifies the window, so a pending run stays bound to it.</param>
/// <param name="Server">The connected server; null when the window is not connected.</param>
/// <param name="Database">The window's current database.</param>
/// <param name="Text">The editor's whole text.</param>
/// <param name="Selection">The selected text; null without a selection.</param>
/// <param name="CaretStatement">The statement at the caret.</param>
/// <param name="LastRun">The outcome of the window's last run, whoever started it.</param>
/// <param name="Environment">The environment Didyma's rules give the server and database; null when no rule matches.</param>
/// <param name="LastRunByAssistant">The window's last run was one the assistant started (<see cref="IAssistantHost.RunAsync"/>), not the user's.</param>
public sealed record EditorState(string WindowId, string? Server, string? Database, string Text, string? Selection, string? CaretStatement,
    RunOutcome? LastRun, ServerEnvironment? Environment, bool LastRunByAssistant = false);

/// <summary>One distinct value of a column and how often it occurs in the sampled rows.</summary>
public sealed record SampleValue(string? Value, long Count);

/// <summary>The first rows of a result set, every value as the grid shows it.</summary>
public sealed record ResultRows(IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<string?>> Rows);

/// <summary>What a code search found.</summary>
/// <param name="Unread">The databases whose code was not searched: not read yet, or not readable for this login.</param>
public sealed record CodeSearchOutcome(SearchResult Found, IReadOnlyList<string> Unread);

/// <summary>What the assistant's tools need from SSMS: the active query window, its connection and catalogs.</summary>
public interface IAssistantHost
{
    /// <summary>The active query window; null when none is open.</summary>
    Task<EditorState?> ReadEditorAsync();

    /// <summary>Writes <paramref name="sql"/> into the window as one undo step and selects it; false when it could not be written.</summary>
    Task<bool> WriteSqlAsync(string windowId, string sql, WriteMode mode);

    /// <summary>Selects and runs <paramref name="statement"/> as Didyma runs one statement; null when it is still running after 60 seconds.</summary>
    Task<RunOutcome?> RunAsync(string windowId, string statement, CancellationToken ct);

    /// <summary>
    /// The catalogs of the window's server: the window's current database first (waiting at most 5 seconds for it to
    /// load), then every other database already read, then the rest by name only (no objects yet), so a database can
    /// still be found by its name.
    /// </summary>
    Task<IReadOnlyList<DatabaseCatalog>> CatalogsAsync(string windowId, CancellationToken ct);

    /// <summary>
    /// Up to 20 distinct values of <paramref name="column"/> (its name as the catalog has it) with their counts, from the
    /// first 5,000 rows of <paramref name="table"/> (a name of up to three parts, each in brackets with any ] doubled),
    /// on a separate connection, READ UNCOMMITTED, 5-second timeout.
    /// </summary>
    Task<IReadOnlyList<SampleValue>> SampleValuesAsync(string windowId, string table, string column, CancellationToken ct);

    /// <summary>
    /// SQL Search over the code of the window's server, the window's current database first (waiting at most 5 seconds
    /// for what changed on the server to be read).
    /// </summary>
    Task<CodeSearchOutcome> SearchCodeAsync(string windowId, SearchQuery query, CancellationToken ct);

    /// <summary>
    /// The Query Insights summary of the window's last run; null when there was none. Its first line, the run's
    /// time and counters, holds no data values; the lines after it may quote parameter values and literals.
    /// </summary>
    Task<string?> InsightsSummaryAsync(string windowId);

    /// <summary>The first <paramref name="maxRows"/> rows of the window's last run's first result set; null when there are none.</summary>
    Task<ResultRows?> ReadResultsAsync(string windowId, int maxRows);
}
