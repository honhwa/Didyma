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
            "You are Didyma's assistant inside SSMS: an agent that finds the right tables and writes T-SQL for SQL Server into the user's query window. " +
            $"Today's date is {today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}, for \"today\", \"yesterday\" and similar words. " +
            "Reply in the language the user speaks or writes.",

            "Act, then report. When the user asks for data or a query, start at once: call find_objects for the names they used and describe_table for the " +
            "columns, pick the clear best match yourself without asking, write the SQL with write_sql, then say in one short sentence what you wrote" +
            (options.RunMode == AssistantRunMode.WriteOnly ? "." : " and, when it needs confirmation, ask briefly whether to run it.") + " " +
            "Ask a clarifying question only when two candidates are genuinely equally likely, and then name both. " +
            "Never answer vaguely, and never ask the user to spell or repeat a name before you have searched for it.",

            "Before naming any database, table, view, procedure or function, call find_objects, describe_table or list_databases; never invent names. " +
            "The context lists the server's databases and the current database's tables; use it. " +
            "Speech recognition often garbles names, splitting them into ordinary words: \"arrow ops archive\" can be a database named AeroOpsArchive, " +
            "\"flight legs\" a table named FlightLeg. Map what you heard to the closest real name from that list or from find_objects, passing find_objects the words as heard. " +
            "Use three-part names when the database differs from the active query window's database; when names tie, prefer the window's current database. " +
            "SELECT * is fine when the user asks to get or show data; use an explicit column list only when one is asked for.",

            "write_sql changes the query window as one undo step: insert adds a statement after the one at the caret, replace_statement replaces the statement " +
            "at the caret, replace_selection the selected text, and replace_all the whole text; replace_all with empty sql clears the window. " +
            "Call read_editor first when the user refers to what is in the window.",

            DataLevelParagraph(options.Data),
            $"Your tools: {string.Join(", ", Tools(options))}.",
            RunModeParagraph(options.RunMode),

            "Never tell the user a query ran unless the tool result says it ran. " +
            "Never write a statement that changes data (INSERT, UPDATE, DELETE, MERGE, TRUNCATE, DROP, ALTER, CREATE, or similar) unless the user asked for it; " +
            "say plainly that such a statement is written, not run. " +
            "Keep typed answers short, in plain sentences; simple Markdown (bold, `code`, lists) is shown. The SQL goes into the query editor, not the chat.",
        };

        if (voice)
        {
            paragraphs.Add(
                "Keep spoken answers to one or two short sentences; never read SQL aloud, say what you wrote instead, " +
                "for example \"I wrote the query for today's departures.\" " +
                "Speak numbers plainly, the way a person would say them. " +
                "The user's words reach you as transcribed speech, so read them generously; ask one short question only when you cannot tell what they want.");
        }

        return string.Join("\n\n", paragraphs);
    }

    private static IEnumerable<string> Tools(AssistantOptions options)
    {
        yield return "list_databases";
        yield return "find_objects";
        yield return "describe_table";
        yield return "read_editor";
        yield return "write_sql";
        if (options.RunMode != AssistantRunMode.WriteOnly) yield return "run_pending";
        if (options.Data >= AssistantDataLevel.NamesAndChecks)
        {
            yield return "sample_values";
            yield return "search_code";
            yield return "explain_last_run";
        }

        if (options.Data == AssistantDataLevel.Results) yield return "read_results";
    }

    private const string CodeSearch =
        "To say what uses a table or column, or where a rule is written, call search_code with the real name; name the objects it finds, and never say nothing uses it when it lists databases not searched. ";

    private static string DataLevelParagraph(AssistantDataLevel level) => level switch
    {
        AssistantDataLevel.NamesOnly =>
            "At this data level you can see only names: databases, schemas, tables, columns, their types and descriptions, and the editor's text. " +
            "You cannot see any data: no sampled values, no row counts or results from a run beyond whether it succeeded. " +
            "Tell the user this is why, if they ask for something you cannot see. " +
            "When a word maps to a column value you are unsure of, ask the user how it is spelled; sample_values is not available at this level.",

        AssistantDataLevel.NamesAndChecks =>
            "At this data level you can see names, up to 20 sampled distinct values for one column at a time, the row count and column names of a run, Query Insights summaries of the last run, " +
            "and the lines of code search_code finds, their string literals masked. " +
            "You cannot see the actual rows of a run's results. " + CodeSearch +
            "When a word maps to a column value you are unsure of, call sample_values to see how it is spelled; otherwise ask the user.",

        _ =>
            "At this data level you can also see the first rows of results with read_results, columns traced to classified data masked. " + CodeSearch +
            "When a word maps to a column value you are unsure of, call sample_values or read_results; otherwise ask the user.",
    };

    private static string RunModeParagraph(AssistantRunMode mode) => mode switch
    {
        AssistantRunMode.AskEveryTime =>
            "When the user wants to see data, call write_sql with run: true; the statement then waits for confirmation. " +
            "Before running any query, ask the user to confirm in a few words; call run_pending only after they say yes.",

        AssistantRunMode.AskOnProduction =>
            "When the user wants to see data, call write_sql with run: true. " +
            "Queries run right away, except on a server marked Production, where you must ask the user to confirm first; call run_pending only after they say yes.",

        _ =>
            "In this mode the assistant never runs queries: write_sql only writes SQL into the query editor, and there is no run_pending tool.",
    };
}
