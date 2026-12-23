using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Didyma.Core.Assistant;
using Didyma.Core.Catalog;
using Didyma.Core.Safety;
using Didyma.Core.Search;

namespace Didyma.Core.Tests.Assistant;

/// <summary>An SSMS stand-in: one query window on the airline catalogs, recording what the toolbox asks of it.</summary>
internal sealed class FakeHost : IAssistantHost
{
    public static IReadOnlyList<DatabaseCatalog> Catalogs { get; } = new[]
    {
        new DatabaseCatalog("AeroOps", new[]
        {
            FlightLeg(),
            new DbObject("crm", "Passenger", ObjectKind.Table, new[]
            {
                new ColumnInfo("PassengerId", "INT", false, true, true),
                new ColumnInfo("FullName", "NVARCHAR(200)", false, false, false, Classification: new Classification("Confidential", "Name", 30)),
                new ColumnInfo("Email", "NVARCHAR(320)", true, false, false),
            }),
            new DbObject("fleet", "Aircraft", ObjectKind.Table, new[]
            {
                new ColumnInfo("AircraftId", "INT", false, true, true),
                new ColumnInfo("Registration", "VARCHAR(10)", false, false, false),
            }),
        }, Array.Empty<ForeignKey>()),
        new DatabaseCatalog("AeroOpsArchive", new[] { FlightLeg() }, Array.Empty<ForeignKey>()),
    };

    public EditorState? Editor { get; set; } = new("window-1", "localhost", "AeroOps", "", null, null, null, ServerEnvironment.Development);

    public RunOutcome RunResult { get; set; } = new(true, null, null, null, new[] { new ResultShape(2, new[] { "FlightLegId" }) });

    public ResultRows? Results { get; set; }

    public string? Insights { get; set; }

    /// <summary>Thrown by SampleValuesAsync when set, as a failing host call.</summary>
    public Exception? SampleError { get; set; }

    public IReadOnlyList<SampleValue> SampleResult { get; set; } = new[] { new SampleValue("IST", 12), new SampleValue("ESB", 3) };

    public int? RowsAsked { get; private set; }

    public List<string> Runs { get; } = new();

    public List<(string Sql, WriteMode Mode)> Writes { get; } = new();

    public List<(string Table, string Column)> Samples { get; } = new();

    public Task<EditorState?> ReadEditorAsync() => Task.FromResult(Editor);

    public Task<bool> WriteSqlAsync(string windowId, string sql, WriteMode mode)
    {
        Writes.Add((sql, mode));
        // Like the editor: the written statement now stands in the window's text, or is all of it.
        if (Editor is not null) Editor = Editor with { Text = mode == WriteMode.ReplaceAll ? sql : Editor.Text + "\r\n" + sql };
        return Task.FromResult(true);
    }

    /// <summary>Called while a run is going, as the user may change settings meanwhile.</summary>
    public Action? OnRun { get; set; }

    public Task<RunOutcome?> RunAsync(string windowId, string statement, CancellationToken ct)
    {
        Runs.Add(statement);
        OnRun?.Invoke();
        // Like SSMS: the window's last run is now the assistant's.
        if (Editor is not null) Editor = Editor with { LastRun = RunResult, LastRunByAssistant = true };
        return Task.FromResult<RunOutcome?>(RunResult);
    }

    public Task<IReadOnlyList<DatabaseCatalog>> CatalogsAsync(string windowId, CancellationToken ct) => Task.FromResult(Catalogs);

    public Task<IReadOnlyList<SampleValue>> SampleValuesAsync(string windowId, string table, string column, CancellationToken ct)
    {
        Samples.Add((table, column));
        if (SampleError is not null) throw SampleError;
        return Task.FromResult(SampleResult);
    }

    /// <summary>The code SearchCodeAsync searches, really; and the databases it says were not searched.</summary>
    public List<CodeObject> Code { get; } = new();

    public IReadOnlyList<string> Unread { get; set; } = Array.Empty<string>();

    public List<SearchQuery> CodeQueries { get; } = new();

    public Task<CodeSearchOutcome> SearchCodeAsync(string windowId, SearchQuery query, CancellationToken ct)
    {
        CodeQueries.Add(query);
        return Task.FromResult(new CodeSearchOutcome(CodeSearch.Find(new[] { new CodeIndex("AeroOps", Code, default, 0) }, Array.Empty<CodeObject>(), query, ct), Unread));
    }

    public Task<string?> InsightsSummaryAsync(string windowId) => Task.FromResult(Insights);

    public Task<ResultRows?> ReadResultsAsync(string windowId, int maxRows)
    {
        RowsAsked = maxRows;
        return Task.FromResult(Results);
    }

    private static DbObject FlightLeg() => new("ops", "FlightLeg", ObjectKind.Table, new[]
    {
        new ColumnInfo("FlightLegId", "INT", false, true, true),
        new ColumnInfo("Origin", "CHAR(3)", false, false, false),
        new ColumnInfo("Destination", "CHAR(3)", false, false, false),
        new ColumnInfo("ScheduledDeparture", "DATETIME2(0)", false, false, false),
        new ColumnInfo("Status", "VARCHAR(20)", false, false, false),
    });
}
