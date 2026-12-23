using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Didyma.Core.Catalog;
using Didyma.Core.Completion;
using Didyma.Core.Navigation;
using Didyma.Core.Parsing;
using Didyma.Core.Safety;
using Didyma.Core.Search;
using Newtonsoft.Json.Linq;

namespace Didyma.Core.Assistant;

/// <summary>Something the assistant did in the query window, for the panel to show.</summary>
/// <param name="Kind">written, ran, pending (waits for the user's confirmation), not-run (data-changing or not connected) or refused (run_pending said no).</param>
/// <param name="Sql">The statement concerned, if any.</param>
/// <param name="Text">Why it did not run, or that it is still running; null otherwise.</param>
/// <param name="WindowId">The query window the statement was written to (<see cref="EditorState.WindowId"/>), so the panel acts on that window only.</param>
/// <param name="Outcome">A run's outcome as the model was told it (at the data level); null for other actions or a run still going.</param>
public sealed record AssistantAction(string Kind, string? Sql, string? Text, string WindowId, JObject? Outcome = null);

/// <summary>
/// The tools the Gemini models call, declared for the current data level and run mode, run against
/// the query window active when each is called. Didyma, not the model, enforces the data level and
/// the run confirmation. Safe to call from any thread; <see cref="InvokeAsync"/> never throws.
/// </summary>
public sealed class AssistantToolbox
{
    private const int MaxEditorText = 20_000, MaxResultRows = 50, MaxSampleValue = 200, MaxCodeHits = 20, MaxCodeLine = 200;
    private const string NoWindow = "No query window is open", NotConnected = "The query window is not connected", Classified = "(classified)";

    private readonly IAssistantHost _host;
    private readonly Func<AssistantOptions> _options;
    private readonly object _gate = new();
    private int _userTurns;
    private PendingRun? _pending;
    private (string WindowId, string Sql)? _lastRun;

    /// <param name="Turn">The user-turn count when it was proposed: it runs only after a later user turn.</param>
    private sealed record PendingRun(string WindowId, string Sql, int Turn);

    /// <summary>Tools acting through <paramref name="host"/> within <paramref name="options"/>.</summary>
    /// <param name="options">Read on every call, so a settings change applies to the next tool call.</param>
    public AssistantToolbox(IAssistantHost host, Func<AssistantOptions> options)
    {
        _host = host;
        _options = options;
    }

    /// <summary>
    /// Raised for each write, run, pending run and refusal, on whatever thread runs the tool (often a
    /// thread-pool thread), so a UI listener must marshal to its own thread. A listener's exception is
    /// swallowed: it must not turn a write or run that already happened into a tool error.
    /// </summary>
    public event Action<AssistantAction>? ActionTaken;

    /// <summary>The Gemini <c>functionDeclarations</c> the current options allow; tools above them are not declared.</summary>
    public JArray Declarations() => Declarations(_options());

    /// <summary>The user spoke or typed: a pending run proposed before now may run.</summary>
    public void UserTurn()
    {
        lock (_gate) _userTurns++;
    }

    /// <summary>
    /// A pending card's Run: the click is the user's reply only when <paramref name="sql"/> is the statement
    /// waiting, so confirming an older card never lets a newer statement run. True when it counted.
    /// </summary>
    public bool UserConfirmed(string? sql)
    {
        lock (_gate)
        {
            if (sql is null || _pending?.Sql != sql) return false;
            _userTurns++;
            return true;
        }
    }

    /// <summary>The user declined the pending run ("Not now"): it is dropped, and <see cref="ActionTaken"/> says so.</summary>
    public void CancelPending()
    {
        PendingRun? pending;
        lock (_gate)
        {
            pending = _pending;
            _pending = null;
        }

        if (pending is not null) Raise("refused", pending.Sql, "Not run: the user declined.", pending.WindowId);
    }

    /// <summary>Runs tool <paramref name="name"/>; failures come back as <c>{"error": "..."}</c>.</summary>
    public async Task<JObject> InvokeAsync(string name, JObject args, CancellationToken ct)
    {
        AssistantOptions? options = null;
        try
        {
            options = _options();
            if (!Declarations(options).Any(d => (string?)d["name"] == name)) return Error($"There is no tool {name} at this data level and run mode");

            var editor = await _host.ReadEditorAsync().ConfigureAwait(false);
            if (editor is null) return Error(NoWindow);
            return name switch
            {
                "list_databases" => await ListDatabasesAsync(editor, ct).ConfigureAwait(false),
                "find_objects" => await FindObjectsAsync(editor, args, ct).ConfigureAwait(false),
                "describe_table" => await DescribeTableAsync(editor, args, ct).ConfigureAwait(false),
                "search_code" => await SearchCodeAsync(editor, args, options.Data, ct).ConfigureAwait(false),
                "read_editor" => ReadEditor(editor, options.Data),
                "write_sql" => await WriteSqlAsync(editor, args, options, ct).ConfigureAwait(false),
                "run_pending" => await RunPendingAsync(editor, (string?)args["sql"], options.Data, ct).ConfigureAwait(false),
                "sample_values" => await SampleValuesAsync(editor, args, ct).ConfigureAwait(false),
                "explain_last_run" => await ExplainLastRunAsync(editor, options.Data).ConfigureAwait(false),
                "read_results" => await ReadResultsAsync(editor, args, ct).ConfigureAwait(false),
                _ => Error("Unknown tool: " + name),
            };
        }
        catch (Exception ex)
        {
            // A host error can quote a data value (a conversion error does): below level 3 mask it as run messages are.
            return Error(options?.Data == AssistantDataLevel.Results ? ex.Message : RunOutcome.Mask(ex.Message));
        }
    }

    private async Task<JObject> ListDatabasesAsync(EditorState editor, CancellationToken ct)
    {
        if (editor.Server is null) return Error(NotConnected);
        var catalogs = await _host.CatalogsAsync(editor.WindowId, ct).ConfigureAwait(false);
        return new JObject { ["current"] = editor.Database, ["databases"] = new JArray(catalogs.Select(c => c.Name)) };
    }

    private async Task<JObject> FindObjectsAsync(EditorState editor, JObject args, CancellationToken ct)
    {
        if (editor.Server is null) return Error(NotConnected);
        var text = (string?)args["text"];
        if (string.IsNullOrWhiteSpace(text)) return Error("text is required");

        var catalogs = await _host.CatalogsAsync(editor.WindowId, ct).ConfigureAwait(false);
        return new JObject { ["objects"] = new JArray(SchemaSearch.Find(catalogs, text!, (string?)args["kind"])) };
    }

    private async Task<JObject> DescribeTableAsync(EditorState editor, JObject args, CancellationToken ct)
    {
        if (editor.Server is null) return Error(NotConnected);
        var name = (string?)args["name"];
        if (string.IsNullOrWhiteSpace(name)) return Error("name is required");

        foreach (var (catalog, obj) in Resolve(await _host.CatalogsAsync(editor.WindowId, ct).ConfigureAwait(false), name!))
        {
            return SchemaSearch.Describe(catalog, obj);
        }

        return Error(NoObject(name!));
    }

    private async Task<JObject> SearchCodeAsync(EditorState editor, JObject args, AssistantDataLevel level, CancellationToken ct)
    {
        if (editor.Server is null) return Error(NotConnected);
        var text = ((string?)args["text"])?.Trim();
        if (string.IsNullOrEmpty(text)) return Error("text is required");

        // The name on its own first (Leg is not FlightLeg); only when that is nowhere, as part of other words.
        var query = new SearchQuery(text!, PatternMode.Plain, WholeWord: true, MatchOn.Code, CodeKinds.Named((string?)args["kind"]), null, 0);
        var outcome = await _host.SearchCodeAsync(editor.WindowId, query, ct).ConfigureAwait(false);
        if (outcome.Found.Hits.Count == 0) outcome = await _host.SearchCodeAsync(editor.WindowId, query with { WholeWord = false }, ct).ConfigureAwait(false);
        if (outcome.Found.Error is { } error) return Error(error);

        var hits = outcome.Found.Hits;
        var result = new JObject
        {
            ["objects"] = new JArray(hits.Take(MaxCodeHits).Select(hit => new JObject
            {
                ["name"] = FullName(hit.Object),
                ["kind"] = CodeKinds.Label(hit.Object.Kind).ToLowerInvariant(),
                ["matches"] = hit.HitCount,
                ["line"] = hit.FirstLine,
                ["code"] = CodeLine(hit.Object.Definition ?? "", hit.FirstLine, literals: level == AssistantDataLevel.Results),
            })),
        };
        if (hits.Count > MaxCodeHits) result["more"] = hits.Count - MaxCodeHits;
        if (outcome.Unread.Count > 0) result["notSearched"] = new JArray(outcome.Unread);
        return result;
    }

    private static string FullName(CodeObject o) => o.Kind == CodeKind.JobStep
        ? $"SQL Agent job {o.Parent}, step {o.Name}"
        : string.Join(".", new[] { o.Database, o.Schema, o.Name }.Where(p => p.Length > 0).Select(SqlIdentifier.Quote));

    /// <summary>
    /// Line <paramref name="line"/> (from 1) of <paramref name="code"/>, at most 200 characters. Without <paramref name="literals"/>
    /// its strings, also those in comments, read '…'; the whole code is looked at, since a string can start lines before.
    /// </summary>
    private static string CodeLine(string code, int line, bool literals)
    {
        if (!literals)
        {
            var masked = new StringBuilder();
            var at = 0;
            foreach (var token in SqlTokenizer.Tokenize(code))
            {
                var text = code.Substring(token.Start, token.Length);
                var hidden = token.Kind == TokenKind.String || (token.Kind == TokenKind.QuotedIdentifier && text[0] == '"') ? "'…'" + new string('\n', text.Count(c => c == '\n'))
                    : token.Kind == TokenKind.Comment ? Regex.Replace(text, "'[^'\n]*'?|\"[^\"\n]*\"?", "'…'")
                    : null;
                if (hidden is null) continue;
                masked.Append(code, at, token.Start - at).Append(hidden);
                at = token.Start + token.Length;
            }

            code = masked.Append(code, at, code.Length - at).ToString();
        }

        var found = code.Split('\n').ElementAtOrDefault(line - 1)?.Trim() ?? "";
        return found.Length <= MaxCodeLine ? found : found.Substring(0, MaxCodeLine) + "…";
    }

    private static JObject ReadEditor(EditorState editor, AssistantDataLevel level)
    {
        var json = new JObject
        {
            ["server"] = editor.Server,
            ["database"] = editor.Database,
            ["text"] = Cap(editor.Text),
            ["selection"] = Cap(editor.Selection),
            ["caretStatement"] = Cap(editor.CaretStatement),
        };
        if (new[] { editor.Text, editor.Selection, editor.CaretStatement }.Any(t => t?.Length > MaxEditorText)) json["truncated"] = true;
        if (editor.LastRun is not null) json["lastRun"] = editor.LastRun.ToJson(level);
        return json;
    }

    private async Task<JObject> WriteSqlAsync(EditorState editor, JObject args, AssistantOptions options, CancellationToken ct)
    {
        var sql = (string?)args["sql"] ?? "";
        WriteMode? mode = (string?)args["mode"] switch
        {
            "insert" => WriteMode.Insert,
            "replace_statement" => WriteMode.ReplaceStatement,
            "replace_selection" => WriteMode.ReplaceSelection,
            "replace_all" => WriteMode.ReplaceAll,
            _ => null,
        };
        if (mode is null) return Error("mode must be insert, replace_statement, replace_selection or replace_all");
        var clear = string.IsNullOrWhiteSpace(sql);
        if (clear && mode != WriteMode.ReplaceAll) return Error("sql is required");

        if (!await _host.WriteSqlAsync(editor.WindowId, sql, mode.Value).ConfigureAwait(false)) return Error("The SQL could not be written to the query window");
        Raise("written", sql, null, editor.WindowId);

        var result = new JObject { ["written"] = true };
        // Write-only declares no run argument; one sent anyway is ignored. A cleared window has nothing to run.
        if (options.RunMode == AssistantRunMode.WriteOnly || (bool?)args["run"] != true || clear) return result;
        if (!ReadOnlySql.IsReadOnly(sql!)) return NotRun(result, editor.WindowId, sql!, "Not run: changes data");
        if (editor.Server is null) return NotRun(result, editor.WindowId, sql!, NotConnected);

        if (options.RunMode == AssistantRunMode.AskEveryTime || editor.Environment == ServerEnvironment.Production)
        {
            lock (_gate) _pending = new PendingRun(editor.WindowId, sql!, _userTurns); // replaces any older pending run
            Raise("pending", sql, null, editor.WindowId);
            result["run"] = "confirm";
            result["ask"] = "Ask the user whether to run it.";
            return result;
        }

        return await RunAsync(result, editor.WindowId, sql!, options.Data, ct).ConfigureAwait(false);
    }

    /// <param name="confirmed">The statement the user confirmed (a card's Run passes its own); null when the model calls after a spoken or typed yes.</param>
    private async Task<JObject> RunPendingAsync(EditorState editor, string? confirmed, AssistantDataLevel level, CancellationToken ct)
    {
        PendingRun? pending;
        lock (_gate) pending = _pending;
        var holds = pending is not null && StatementSplitter.Find(editor.Text, pending.Sql) is not null; // splitting a long script stays outside the lock

        string? refusal;
        lock (_gate)
        {
            refusal =
                _pending is null || pending is null ? "There is nothing to run: no statement waits for confirmation" :
                !ReferenceEquals(_pending, pending) || (confirmed is not null && confirmed != pending.Sql) ? "The statement waiting for confirmation changed meanwhile; ask the user again" :
                pending.Turn == _userTurns ? "The user has given no reply since the run was proposed; ask, and call run_pending only after a yes" :
                pending.WindowId != editor.WindowId ? "The statement waits in another query window; ask the user to switch back to it" :
                !holds ? "The statement changed in the editor since it was proposed; write it again with write_sql" :
                editor.Server is null ? NotConnected :
                null;
            if (refusal is null) _pending = null; // one confirmation, one run
        }

        if (refusal is not null)
        {
            Raise("refused", pending?.Sql, refusal, pending?.WindowId ?? editor.WindowId);
            return Error(refusal);
        }

        return await RunAsync(new JObject(), editor.WindowId, pending!.Sql, level, ct).ConfigureAwait(false);
    }

    private async Task<JObject> RunAsync(JObject result, string windowId, string sql, AssistantDataLevel level, CancellationToken ct)
    {
        lock (_gate) _lastRun = (windowId, sql);
        var run = await _host.RunAsync(windowId, sql, ct).ConfigureAwait(false);
        // The data level may have gone down while it ran: the lower one applies.
        var outcome = run?.ToJson((AssistantDataLevel)Math.Min((int)level, (int)_options().Data));
        Raise("ran", sql, outcome is null ? "Still running after 60 seconds" : null, windowId, outcome?.DeepClone() as JObject);
        result["run"] = "ran";
        if (outcome is null) result["stillRunning"] = true;
        else result["outcome"] = outcome;
        return result;
    }

    private JObject NotRun(JObject result, string windowId, string sql, string reason)
    {
        Raise("not-run", sql, reason, windowId);
        result["run"] = "not-run";
        result["reason"] = reason;
        return result;
    }

    private async Task<JObject> SampleValuesAsync(EditorState editor, JObject args, CancellationToken ct)
    {
        if (editor.Server is null) return Error(NotConnected);
        var table = (string?)args["table"];
        var columnName = ((string?)args["column"])?.Trim().Trim('[', ']');
        if (string.IsNullOrWhiteSpace(table) || string.IsNullOrEmpty(columnName)) return Error("table and column are required");

        foreach (var (catalog, obj) in Resolve(await _host.CatalogsAsync(editor.WindowId, ct).ConfigureAwait(false), table!))
        {
            var column = obj.Columns.FirstOrDefault(c => string.Equals(c.Name, columnName, StringComparison.OrdinalIgnoreCase));
            if (column is null) return Error($"{obj.Schema}.{obj.Name} has no column {columnName}; call describe_table");
            if (column.Classification is not null) return Error($"{obj.Schema}.{obj.Name}.{column.Name} is classified ({column.Classification.Summary}); its values may not be sampled");

            var quoted = string.Join(".", new[] { catalog.Name, obj.Schema, obj.Name }.Select(SqlIdentifier.Bracket));
            var values = await _host.SampleValuesAsync(editor.WindowId, quoted, column.Name, ct).ConfigureAwait(false);
            return new JObject
            {
                ["values"] = new JArray(values.Select(v => new JObject
                {
                    ["value"] = v.Value is { Length: > MaxSampleValue } text ? text.Substring(0, MaxSampleValue) + "…" : v.Value,
                    ["count"] = v.Count,
                })),
            };
        }

        return Error(NoObject(table!));
    }

    private async Task<JObject> ExplainLastRunAsync(EditorState editor, AssistantDataLevel level)
    {
        var summary = await _host.InsightsSummaryAsync(editor.WindowId).ConfigureAwait(false);
        if (summary is null) return Error("There was no run in this query window to explain");

        // Plan findings can quote parameter values and literals; the first line, the run's counters, holds none.
        var lines = summary.Split('\n');
        if (level != AssistantDataLevel.Results) summary = string.Join("\n", lines.Take(1).Concat(lines.Skip(1).Select(RunOutcome.Mask)));
        return new JObject { ["summary"] = summary };
    }

    private async Task<JObject> ReadResultsAsync(EditorState editor, JObject args, CancellationToken ct)
    {
        if (editor.Server is null) return Error(NotConnected);
        var maxRows = Math.Max(1, Math.Min(MaxResultRows, (int?)args["max_rows"] ?? MaxResultRows));
        var results = await _host.ReadResultsAsync(editor.WindowId, maxRows).ConfigureAwait(false);
        if (results is null) return Error("There are no results in this query window");

        // R2, widened to always mask the superset: the whole editor text plus the assistant's own last run
        // in this window, which may have left the editor since.
        var scripts = new List<string> { editor.Text };
        var ownRun = false;
        lock (_gate)
        {
            if (_lastRun is { } own && own.WindowId == editor.WindowId)
            {
                scripts.Add(own.Sql);
                ownRun = editor.LastRunByAssistant;
            }
        }

        var catalogs = await _host.CatalogsAsync(editor.WindowId, ct).ConfigureAwait(false);
        var classified = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // When the window's last run was not the assistant's own, its statement may be gone from the editor: then any column
        // named like a classified column in any loaded catalog is masked too.
        if (!ownRun) classified.UnionWith(catalogs.SelectMany(c => c.Objects).SelectMany(o => o.Columns).Where(c => c.Classification is not null).Select(c => c.Name));
        var unsure = false;
        foreach (var script in scripts)
        {
            var ctes = StatementTables.CteNames(script);
            foreach (var table in StatementTables.Referenced(script))
            {
                var found = Resolve(catalogs, table, everySchema: true).ToList();
                classified.UnionWith(found.SelectMany(f => f.Object.Columns).Where(c => c.Classification is not null).Select(c => c.Name));
                // A table Didyma cannot place may hold a classified column, so then every column is masked. The script's own
                // CTEs, #temp tables and table variables, and the system views, hold none.
                var (database, schema, name) = Parts(table);
                unsure |= found.Count == 0 && (name.Length == 0 || name[0] is not ('#' or '@')) && !(database is null && schema is null && ctes.Contains(name)) &&
                          !string.Equals(schema, "sys", StringComparison.OrdinalIgnoreCase) && !string.Equals(schema, "INFORMATION_SCHEMA", StringComparison.OrdinalIgnoreCase);
            }
        }

        var masked = results.Columns.Select(c => unsure || classified.Contains(c)).ToList();
        return new JObject
        {
            ["columns"] = new JArray(results.Columns),
            // A value without a column name cannot be checked, so it is masked too.
            ["rows"] = new JArray(results.Rows.Take(maxRows).Select(row => new JArray(row.Select((value, i) => i >= masked.Count || masked[i] ? Classified : value)))),
        };
    }

    /// <summary>
    /// The objects a one-, two- or three-part name (brackets allowed) may stand for: in the named
    /// database, else in every catalog that has it, the current database first (R1). Without a
    /// schema, dbo wins, or with <paramref name="everySchema"/> every schema's object of that name comes.
    /// </summary>
    private static IEnumerable<(DatabaseCatalog Catalog, DbObject Object)> Resolve(IReadOnlyList<DatabaseCatalog> catalogs, string name, bool everySchema = false)
    {
        var (database, schema, objectName) = Parts(name);
        if (objectName.Length == 0) yield break;

        foreach (var catalog in catalogs)
        {
            if (database is not null && !string.Equals(catalog.Name, database, StringComparison.OrdinalIgnoreCase)) continue;
            if (everySchema && schema is null)
            {
                foreach (var obj in catalog.Objects.Where(o => string.Equals(o.Name, objectName, StringComparison.OrdinalIgnoreCase))) yield return (catalog, obj);
            }
            else if (catalog.Find(schema, objectName) is { } obj)
            {
                yield return (catalog, obj);
            }
        }
    }

    /// <summary>A dotted name's last three parts, unbracketed; a missing or skipped (Db..T) part is null.</summary>
    private static (string? Database, string? Schema, string Name) Parts(string name)
    {
        var parts = new List<string> { "" };
        foreach (var token in SqlTokenizer.Tokenize(name))
        {
            if (token.Kind == TokenKind.Dot) parts.Add("");
            else if (!token.IsTrivia) parts[parts.Count - 1] += token.Name;
        }

        string? Part(int fromRight) => parts.Count > fromRight && parts[parts.Count - 1 - fromRight].Length > 0 ? parts[parts.Count - 1 - fromRight] : null;
        return (Part(2), Part(1), parts[parts.Count - 1]);
    }

    private static JArray Declarations(AssistantOptions options)
    {
        var canRun = options.RunMode != AssistantRunMode.WriteOnly;
        var write = new JObject
        {
            ["sql"] = Parameter("STRING", "The T-SQL to write; empty only with replace_all, to clear the window."),
            ["mode"] = Parameter("STRING", "insert: a new statement after the one at the caret; replace_statement: in place of the statement at the caret; " +
                "replace_selection: in place of the selected text; replace_all: in place of the window's whole text (empty sql clears it).",
                "insert", "replace_statement", "replace_selection", "replace_all"),
        };
        if (canRun) write["run"] = Parameter("BOOLEAN", "Run it after writing. Only read-only statements run, and the user may have to confirm first.");

        var tools = new JArray
        {
            Tool("list_databases", "The names of every database on the active query window's server, and the window's current database."),
            Tool("find_objects", "Call before naming any database, table, view, procedure or function; resolves spoken or typed shorthand, initials, words and " +
                                 "names garbled by speech recognition to up to 10 candidates with three-part names, best first.",
                new JObject
                {
                    ["text"] = Parameter("STRING", "The name as the user said or typed it, words as heard."),
                    ["kind"] = Parameter("STRING", "Only objects of this kind.", "database", "table", "view", "synonym", "procedure", "function"),
                }, "text"),
            Tool("describe_table", "Call before writing SQL against a table or view: its columns (type, key, description, classification), description and foreign keys.",
                new JObject { ["name"] = Parameter("STRING", "A one-, two- or three-part name, as find_objects returned it.") }, "name"),
            Tool("read_editor", "Reads the active query window: server, current database, its text, the selection, the statement at the caret and the last run's outcome. Call when the user refers to the query, the editor or the last run."),
            Tool("write_sql", "Writes T-SQL into the active query window as one undo step and selects it. Use for every query you write, and to change or clear " +
                              "the window's text when the user asks; never put SQL in your answer.", write, "sql", "mode"),
        };
        if (canRun) tools.Add(Tool("run_pending", "Runs the statement that waits for confirmation. Call only after the user said yes to running it."));
        if (options.Data >= AssistantDataLevel.NamesAndChecks)
        {
            tools.Add(Tool("sample_values", "Up to 20 distinct values of one column with their counts, from the first 5,000 rows. Call to spell a filter value as the data has it (\"IST\", not \"Istanbul\").",
                new JObject { ["table"] = Parameter("STRING", "A one-, two- or three-part name."), ["column"] = Parameter("STRING", "The column's name.") }, "table", "column"));
            tools.Add(Tool("search_code", "Where a table, column, procedure or piece of text is used: the views, procedures, functions, triggers, constraints and SQL Agent job steps " +
                                          "of every database on the server whose code contains it, with the first matching line. Call when the user asks what uses or changes something, or where a rule is written.",
                new JObject
                {
                    ["text"] = Parameter("STRING", "What to look for as the code spells it: a bare name (FlightLeg) without schema or brackets, or a phrase."),
                    ["kind"] = Parameter("STRING", "Only code of this kind.", "view", "procedure", "function", "trigger", "constraint", "job"),
                }, "text"));
            tools.Add(Tool("explain_last_run", "The Query Insights summary of the last run in the active query window: time, CPU, reads, top waits and plan findings with fixes. Call when the user asks why a query was slow or what it did."));
        }

        if (options.Data == AssistantDataLevel.Results)
        {
            tools.Add(Tool("read_results", "The first rows of the last run's first result set, classified columns masked. Call when the user asks about the results.",
                new JObject { ["max_rows"] = Parameter("INTEGER", "How many rows, 1 to 50.") }, "max_rows"));
        }

        return tools;
    }

    private static JObject Tool(string name, string description, JObject? properties = null, params string[] required)
    {
        var tool = new JObject { ["name"] = name, ["description"] = description };
        // A tool without arguments omits "parameters", as Gemini's own examples do.
        if (properties is not null) tool["parameters"] = new JObject { ["type"] = "OBJECT", ["properties"] = properties, ["required"] = new JArray(required) };
        return tool;
    }

    private static JObject Parameter(string type, string description, params string[] values)
    {
        var parameter = new JObject { ["type"] = type, ["description"] = description };
        if (values.Length > 0)
        {
            parameter["format"] = "enum";
            parameter["enum"] = new JArray(values);
        }

        return parameter;
    }

    private void Raise(string kind, string? sql, string? text, string windowId, JObject? outcome = null)
    {
        var action = new AssistantAction(kind, sql, text, windowId, outcome);
        foreach (var listener in ActionTaken?.GetInvocationList() ?? Array.Empty<Delegate>())
        {
            try
            {
                ((Action<AssistantAction>)listener)(action);
            }
            catch (Exception)
            {
                // See ActionTaken: the tool's result stands whatever a listener does.
            }
        }
    }

    private static JObject Error(string message) => new() { ["error"] = message };

    private static string NoObject(string name) => $"No table or view named {name}; call find_objects first";

    private static string? Cap(string? text) => text is null || text.Length <= MaxEditorText ? text : text.Substring(0, MaxEditorText);
}
