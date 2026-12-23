using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace Didyma.Core.Assistant;

/// <summary>How the panel names a tool call while it runs and once it is done, in the user's terms.</summary>
public static class ToolSteps
{
    /// <summary>What tool <paramref name="name"/> is doing with <paramref name="args"/>: "Searching for 'flight leg'".</summary>
    public static string Running(string name, JObject args) => name switch
    {
        "list_databases" => "Listing the databases",
        "find_objects" => $"Searching for '{(string?)args["text"]}'",
        "describe_table" => $"Reading {(string?)args["name"]}",
        "search_code" => $"Searching the code for '{(string?)args["text"]}'",
        "read_editor" => "Reading the query window",
        "write_sql" when Clears(args) => "Clearing the query window",
        "write_sql" => "Writing SQL",
        "run_pending" => "Running…",
        "sample_values" => $"Checking values of {(string?)args["column"]}",
        "explain_last_run" => "Reading the run's cost",
        "read_results" => "Reading results",
        _ => name,
    };

    /// <summary>What tool <paramref name="name"/> did, from its <paramref name="result"/>; the running label when it failed.</summary>
    public static string Done(string name, JObject args, JObject result)
    {
        if (result["error"] is not null) return Running(name, args);
        return name switch
        {
            "list_databases" => Count(result["databases"], "database") + " on the server",
            "find_objects" when result["objects"] is JArray { Count: 0 } => $"Nothing found for '{(string?)args["text"]}'",
            "find_objects" => $"Found {Count(result["objects"], "match", "matches")} for '{(string?)args["text"]}'",
            "describe_table" => $"Read {(string?)args["name"]}",
            "search_code" when result["objects"] is JArray { Count: 0 } && result["notSearched"] is not null => $"Not in the code searched so far: '{(string?)args["text"]}'",
            "search_code" when result["objects"] is JArray { Count: 0 } => $"No code you can read uses '{(string?)args["text"]}'",
            "search_code" => $"Found '{(string?)args["text"]}' in the code of {Count(result["objects"], "object")}" + (result["more"] is null ? "" : " and more"),
            "read_editor" => "Read the query window",
            "write_sql" when Clears(args) => "Cleared the query window",
            "write_sql" when (string?)result["run"] == "ran" => "Wrote and ran SQL: " + RunSummary(result["outcome"] as JObject),
            "write_sql" => "Wrote SQL",
            "run_pending" => RunSummary(result["outcome"] as JObject),
            "sample_values" => $"Checked values of {(string?)args["column"]}",
            "explain_last_run" => "Read the run's cost",
            "read_results" => "Read " + Count(result["rows"], "row") + " of results",
            _ => name,
        };
    }

    /// <summary>
    /// A run's outcome in a few words, as the model was told it: its rows per result set ("37 rows"), that it failed,
    /// or that it is still running (no outcome).
    /// </summary>
    public static string RunSummary(JObject? outcome)
    {
        if (outcome is null) return "Still running after 60 seconds";
        if ((bool?)outcome["succeeded"] == false) return "Failed";
        if (outcome["resultSets"] is not JArray sets) return "Done";
        if (sets.Count == 0) return "Done; no rows returned";
        return string.Join(", ", sets.Select(s => Rows((long?)s["rows"] ?? 0)));
    }

    private static string Rows(long rows) => rows == 1 ? "1 row" : rows.ToString("N0", CultureInfo.CurrentCulture) + " rows";

    private static string Count(JToken? items, string one, string? many = null)
    {
        var count = (items as JArray)?.Count ?? 0;
        return count == 1 ? "1 " + one : count.ToString(CultureInfo.CurrentCulture) + " " + (many ?? one + "s");
    }

    private static bool Clears(JObject args) => (string?)args["mode"] == "replace_all" && string.IsNullOrWhiteSpace((string?)args["sql"]);
}
