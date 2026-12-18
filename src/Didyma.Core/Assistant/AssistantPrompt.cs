using System;
using System.Collections.Generic;
using System.Globalization;

namespace Didyma.Core.Assistant;

/// <summary>Builds the system instruction Gemini receives for every voice or typed conversation.</summary>
public static class AssistantPrompt
{
    /// <summary>The standing instruction for <paramref name="options"/>' data level and run mode, dated <paramref name="today"/>.</summary>
    /// <param name="voice">Add the rules for spoken answers (Live voice sessions).</param>
    public static string Build(AssistantOptions options, DateTime today, bool voice)
    {
        var paragraphs = new List<string>
        {
            "You are Didyma's assistant inside SSMS, writing T-SQL for SQL Server. " +
            $"Today's date is {today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}, for \"today\", \"yesterday\" and similar words. " +
            "Reply in the language the user speaks or writes.",

            "Before naming any database, table, view, procedure or function, call find_objects or describe_table; never invent names. " +
            "Use three-part names when the database differs from the active query window's database; when names tie, prefer the window's current database. " +
            "SELECT * is fine when the user asks to get or show data; use an explicit column list only when one is asked for.",

            DataLevelParagraph(options.Data),
            $"Your tools: {string.Join(", ", Tools(options))}.",
            RunModeParagraph(options.RunMode),

            "Never tell the user a query ran unless the tool result says it ran. " +
            "Never write a statement that changes data (INSERT, UPDATE, DELETE, MERGE, TRUNCATE, DROP, ALTER, CREATE, or similar) unless the user asked for it; " +
            "say plainly that such a statement is written, not run. " +
            "Keep typed answers short: the SQL goes into the query editor, not the chat.",
        };

        if (voice)
        {
            paragraphs.Add(
                "Keep spoken answers to one or two short sentences; never read SQL aloud, say what you wrote instead, " +
                "for example \"I wrote the query for today's departures.\" " +
                "Speak numbers plainly, the way a person would say them.");
        }

        return string.Join("\n\n", paragraphs);
    }

    private static IEnumerable<string> Tools(AssistantOptions options)
    {
        yield return "find_objects";
        yield return "describe_table";
        yield return "read_editor";
        yield return "write_sql";
        if (options.RunMode != AssistantRunMode.WriteOnly) yield return "run_pending";
        if (options.Data >= AssistantDataLevel.NamesAndChecks)
        {
            yield return "sample_values";
            yield return "explain_last_run";
        }

        if (options.Data == AssistantDataLevel.Results) yield return "read_results";
    }

    private static string DataLevelParagraph(AssistantDataLevel level) => level switch
    {
        AssistantDataLevel.NamesOnly =>
            "At this data level you can see only names: databases, schemas, tables, columns, their types and descriptions, and the editor's text. " +
            "You cannot see any data: no sampled values, no row counts or results from a run beyond whether it succeeded. " +
            "Tell the user this is why, if they ask for something you cannot see. " +
            "When a word maps to a column value you are unsure of, ask the user how it is spelled; sample_values is not available at this level.",

        AssistantDataLevel.NamesAndChecks =>
            "At this data level you can see names, up to 20 sampled distinct values for one column at a time, the row count and column names of a run, and Query Insights summaries of the last run. " +
            "You cannot see the actual rows of a run's results. " +
            "When a word maps to a column value you are unsure of, call sample_values to see how it is spelled; otherwise ask the user.",

        _ =>
            "At this data level you can also see the first rows of results with read_results, columns traced to classified data masked. " +
            "When a word maps to a column value you are unsure of, call sample_values or read_results; otherwise ask the user.",
    };

    private static string RunModeParagraph(AssistantRunMode mode) => mode switch
    {
        AssistantRunMode.AskEveryTime =>
            "Before running any query, ask the user to confirm in a few words; call run_pending only after they say yes.",

        AssistantRunMode.AskOnProduction =>
            "Queries run right away, except on a server marked Production, where you must ask the user to confirm first; call run_pending only after they say yes.",

        _ =>
            "In this mode the assistant never runs queries: write_sql only writes SQL into the query editor, and there is no run_pending tool.",
    };
}
