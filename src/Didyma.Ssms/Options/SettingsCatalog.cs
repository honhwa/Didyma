using System.Collections.Generic;
using Didyma.Core.Assistant;
using Didyma.Core.Settings;

namespace Didyma.Ssms.Options;

internal enum SettingKind
{
    Toggle,
    Number,

    /// <summary>One of a few named values, shown as segmented buttons.</summary>
    Choice,

    /// <summary>A line of text, shown full width under the label.</summary>
    Text,

    /// <summary>The Gemini API key: a password box with Show, Test and Remove.</summary>
    ApiKey,

    /// <summary>An editable model picker, filled from the key's own model list.</summary>
    Model,

    /// <summary>Informational text with no control.</summary>
    Note,
}

/// <summary>
/// One row of the settings window. <paramref name="Parent"/> is the switch it depends on, or
/// "!Name" when it only applies while that switch is off; the row greys out otherwise.
/// </summary>
/// <param name="Choices">For a choice: each value's name and the words shown for it.</param>
internal sealed record SettingItem(string Property, string Label, string? Note = null, string? Parent = null,
    SettingKind Kind = SettingKind.Toggle, string? Unit = null, IReadOnlyList<(string Value, string Label)>? Choices = null);

/// <param name="Icon">A 16×16 stroke path drawn in the navigation.</param>
internal sealed record SettingSection(string Title, string Summary, string Icon, IReadOnlyList<SettingItem> Items);

/// <summary>Every setting the window shows, by section. Adding a setting is one line here plus its property in DidymaSettings.</summary>
internal static class SettingsCatalog
{
    public static IReadOnlyList<SettingSection> Sections { get; } = new[]
    {
        new SettingSection("Completion", "The list Didyma opens as you type, and what it offers.",
            "M2.5 4.5h11 M2.5 8h11 M2.5 11.5h7", new[]
            {
                new SettingItem(nameof(DidymaSettings.Completion), "Didyma completion list", "Off: SSMS's own IntelliSense list opens instead."),
                new SettingItem(nameof(DidymaSettings.OpenOnSpace), "Open after FROM, JOIN, USE, INTO and UPDATE", "A space after these words opens the list.", nameof(DidymaSettings.Completion)),
                new SettingItem(nameof(DidymaSettings.LineStartSnippets), "Snippets and keywords at the start of a line", "Ctrl+Space offers them anywhere either way.", nameof(DidymaSettings.Completion)),
                new SettingItem(nameof(DidymaSettings.LinkedServers), "Linked servers and their databases", null, nameof(DidymaSettings.Completion)),
                new SettingItem(nameof(DidymaSettings.DotAfterContainer), "Dot after a database, schema or linked server", "Picking one writes its dot and lists what is inside. Off: only the name.", nameof(DidymaSettings.Completion)),
                new SettingItem(nameof(DidymaSettings.ClassificationMarkers), "Mark classified columns", "A tag beside columns with a sensitivity classification (SQL Server 2019 and later, Azure SQL); its label, information type and rank in the tooltip.", nameof(DidymaSettings.Completion)),
                new SettingItem(nameof(DidymaSettings.ListZoom), "List size", "Ctrl+wheel over the list changes it too.", "!" + nameof(DidymaSettings.ListFollowsZoom), SettingKind.Number, "%"),
                new SettingItem(nameof(DidymaSettings.ListFollowsZoom), "Follow the editor's zoom instead", "The list grows and shrinks with the text."),
            }),
        new SettingSection("Aliases and joins", "How picked tables, columns and joins are written.",
            "M2.5 5.5h4v5h-4z M9.5 5.5h4v5h-4z M6.5 8h3", new[]
            {
                new SettingItem(nameof(DidymaSettings.AutoAlias), "Give picked tables an alias", "ops.FlightLeg AS FL"),
                new SettingItem(nameof(DidymaSettings.UpperCaseAlias), "Upper-case aliases", "SOD rather than sod.", nameof(DidymaSettings.AutoAlias)),
                new SettingItem(nameof(DidymaSettings.AliasWithAs), "Write AS before the alias", "dbo.Orders AS O rather than dbo.Orders O.", nameof(DidymaSettings.AutoAlias)),
                new SettingItem(nameof(DidymaSettings.AliasRules), "Your own aliases",
                    "pattern=alias, separated by ;  A pattern is a table name or schema.table; * is any text, ? one character. An empty alias means none. The first rule that matches wins.",
                    nameof(DidymaSettings.AutoAlias), SettingKind.Text),
                new SettingItem(nameof(DidymaSettings.QualifyColumns), "Alias before column names", "O.OrderDate. With several tables in the query the alias is always written."),
                new SettingItem(nameof(DidymaSettings.QualifyOnlyAmbiguous), "With several tables, alias only shared column names", "OrderDate alone when one table has it, O.Id when several do."),
                new SettingItem(nameof(DidymaSettings.JoinsByNaming), "Joins from column names too", "<Table>Id and same-name columns when the database declares no foreign key."),
                new SettingItem(nameof(DidymaSettings.AddNoLock), "Add WITH (NOLOCK) to tables picked in a SELECT", "Never on the target of INSERT, UPDATE, DELETE or MERGE, nor on a linked server, where SQL Server rejects it."),
            }),
        new SettingSection("Tab and snippets", "What Tab writes for you, and the hints that say so.",
            "M2.5 4v8 M5 8h8.5 M10.5 5l3 3-3 3", new[]
            {
                new SettingItem(nameof(DidymaSettings.TabStar), "SELECT * : Tab writes the column list"),
                new SettingItem(nameof(DidymaSettings.TabInsert), "INSERT INTO or UPDATE table : Tab writes the statement", "INSERT gets a typed VALUES template; UPDATE a SET line per column and an open WHERE."),
                new SettingItem(nameof(DidymaSettings.TabSnippets), "Snippet name : Tab writes the snippet"),
                new SettingItem(nameof(DidymaSettings.TabExec), "EXEC procedure : Tab writes its parameters", "One named argument per line, with its type."),
                new SettingItem(nameof(DidymaSettings.TabHint), "Hint at the caret when Tab can expand", "\"Tab ⇥ write the 12 columns\""),
                new SettingItem(nameof(DidymaSettings.SignatureHelp), "Function parameters above the line", "DATEADD(datepart, number, date) with the argument being typed in bold."),
            }),
        new SettingSection("Editor", "What the query window shows while you read and move around.",
            "M3 3.5h10 M3 6.5h6 M3 9.5h10 M3 12.5h4", new[]
            {
                new SettingItem(nameof(DidymaSettings.HighlightOccurrences), "Highlight every use of the name at the caret", "Aliases, columns, tables and @variables, within the batch."),
                new SettingItem(nameof(DidymaSettings.HighlightPairs), "Highlight the partner of BEGIN, END and CASE", "Shift+F12 or Ctrl+] jumps to it."),
                new SettingItem(nameof(DidymaSettings.HoverInfo), "Show what a name is on mouse hover", "A table's columns, a column's type, a function's signature, a variable's type."),
                new SettingItem(nameof(DidymaSettings.NamedRegions), "Fold --region … --endregion blocks", "A folded block shows the region's name."),
            }),
        new SettingSection("Catalog", "How Didyma reads your servers' tables and columns.",
            "M3 4c0-1 2.2-1.8 5-1.8s5 .8 5 1.8v8c0 1-2.2 1.8-5 1.8s-5-.8-5-1.8z M3 4c0 1 2.2 1.8 5 1.8s5-.8 5-1.8 M3 8c0 1 2.2 1.8 5 1.8s5-.8 5-1.8", new[]
            {
                new SettingItem(nameof(DidymaSettings.PrefetchDatabases), "Read every database in the background", "Off: a database is read the first time completion needs it."),
                new SettingItem(nameof(DidymaSettings.DiskCache), "Keep catalogs on disk between sessions", "The list opens at once after a restart. Stored in %LOCALAPPDATA%\\Didyma\\catalog."),
            }),
        new SettingSection("History and Pocket", "Your query history and the clipboard behind Ctrl+Shift+V.",
            "M8 2.5a5.5 5.5 0 1 0 0 11a5.5 5.5 0 1 0 0-11z M8 5v3.2l2 1.3", new[]
            {
                new SettingItem(nameof(DidymaSettings.RecordHistory), "Record every query you run", "Ctrl+Alt+H opens the history."),
                new SettingItem(nameof(DidymaSettings.HistoryDays), "Keep history for", "Applies after SSMS restarts.", nameof(DidymaSettings.RecordHistory), SettingKind.Number, "days"),
                new SettingItem(nameof(DidymaSettings.WatchClipboard), "Keep what you copy for the Pocket", "In memory only, never written to disk."),
            }),
        new SettingSection("Sessions", "Your open query windows, kept safe if SSMS closes unexpectedly.",
            "M2.8 8a5.2 5.2 0 1 0 1.5-3.7 M2.6 2.4v2.8h2.8 M8 5.5v2.7l1.8 1.1", new[]
            {
                new SettingItem(nameof(DidymaSettings.AutosaveQueries), "Autosave open query windows",
                    "New queries and unsaved edits, with their server and database; never passwords, and never into your files. Stored in %APPDATA%\\Didyma\\sessions, the last 5 sessions."),
                new SettingItem(nameof(DidymaSettings.AutosaveSeconds), "Save every", null, nameof(DidymaSettings.AutosaveQueries), SettingKind.Number, "seconds"),
                new SettingItem(nameof(DidymaSettings.OfferRestoreAfterCrash), "Offer to restore them after SSMS closes unexpectedly",
                    "Didyma > Restore Last Session brings them back any time.", nameof(DidymaSettings.AutosaveQueries)),
            }),
        new SettingSection("Safety", "Second thoughts before risky runs, and where you are connected.",
            "M8 2.2l5 1.8v4c0 3-2.2 5.2-5 6-2.8-.8-5-3-5-6v-4z M6 8l1.5 1.5L10.5 6.5", new[]
            {
                new SettingItem(nameof(DidymaSettings.WarnDangerousStatements), "Ask before DELETE or UPDATE without WHERE, DROP or TRUNCATE",
                    "-- nowarn on a statement's first line skips it; -- nowarn on a line of its own skips everything up to -- endwarn."),
                new SettingItem(nameof(DidymaSettings.WarnOnlyInProduction), "Only on Production servers", null, nameof(DidymaSettings.WarnDangerousStatements)),
                new SettingItem(nameof(DidymaSettings.EnvironmentBar), "Environment bar above each query window", "Production red, Test amber, Development green, Sandbox blue."),
                new SettingItem(nameof(DidymaSettings.Environments), "Environments",
                    "pattern=Environment, separated by ;  A pattern is a server name or server/database; * is any text, ? one character. The first rule that matches wins.",
                    Kind: SettingKind.Text),
                new SettingItem(nameof(DidymaSettings.OpenTransactionNotice), "Say when a run leaves transactions open",
                    "Asked after each run, on a short connection of Didyma's own with VIEW SERVER STATE, or else on the window's own connection between runs."),
                new SettingItem(nameof(DidymaSettings.LongRunNotice), "Notify when a long run ends while SSMS is in the background", "Flashes SSMS in the taskbar and shows how long it took and whether it succeeded."),
                new SettingItem(nameof(DidymaSettings.LongRunSeconds), "Long means at least", null, nameof(DidymaSettings.LongRunNotice), SettingKind.Number, "seconds"),
            }),
        new SettingSection("Insights", "What each run cost, and why: Didyma › Query Insights.",
            "M2.5 11.5a5.5 5.5 0 1 1 11 0 M8 11.5l2.6-3.6 M2.5 13.5h11", new[]
            {
                new SettingItem(nameof(DidymaSettings.InsightsRunCost), "Measure every run: time, CPU, reads and waits",
                    "The difference of the window's session before and after the run. Read on a short connection of Didyma's own with VIEW SERVER STATE; without it on the window's own connection between runs, so a window's first run shows only its time."),
                new SettingItem(nameof(DidymaSettings.InsightsStatusBar), "Show it in the status bar after each run",
                    "Didyma: 2.1 s · CPU 840 ms · 45,210 reads (353 MB) · waits PAGEIOLATCH_SH 820 ms", nameof(DidymaSettings.InsightsRunCost)),
            }),
        new SettingSection("Assistant", "Talk or type to write queries: Didyma › Assistant.",
            "M2.5 3.5h9v6h-5.5l-2 2.2v-2.2h-1.5z M4.7 5.6h4.6 M4.7 7.3h3", new[]
            {
                new SettingItem("", "Gemini API key",
                    "Stored encrypted for your Windows user in %APPDATA%\\Didyma\\assistant.key. Get one at aistudio.google.com.",
                    Kind: SettingKind.ApiKey),
                new SettingItem(nameof(DidymaSettings.AssistantVoiceModel), "Voice model", null, Kind: SettingKind.Model),
                new SettingItem(nameof(DidymaSettings.AssistantTextModel), "Text model", null, Kind: SettingKind.Model),
                new SettingItem(nameof(DidymaSettings.AssistantVoice), "Voice", "Empty uses the model's default voice.", Kind: SettingKind.Text),
                new SettingItem(nameof(DidymaSettings.AssistantSpeak), "Speak answers"),
                new SettingItem(nameof(DidymaSettings.AssistantRunMode), "Before running a query", null, Kind: SettingKind.Choice,
                    Choices: new[]
                    {
                        (nameof(AssistantRunMode.AskEveryTime), "Ask me every time"),
                        (nameof(AssistantRunMode.AskOnProduction), "Ask only on Production servers"),
                        (nameof(AssistantRunMode.WriteOnly), "Never run; only write"),
                    }),
                new SettingItem(nameof(DidymaSettings.AssistantData), "What the assistant may see",
                    "Names only: database, schema, table and column names, types, descriptions, and the editor's text. " +
                    "Names and small checks: plus sampled distinct values for one column at a time, a run's row count and columns, and Query Insights summaries — never result rows. " +
                    "Results too: plus the first rows of results, with classified columns masked.",
                    Kind: SettingKind.Choice,
                    Choices: new[]
                    {
                        (nameof(AssistantDataLevel.NamesOnly), "Names only"),
                        (nameof(AssistantDataLevel.NamesAndChecks), "Names and small checks"),
                        (nameof(AssistantDataLevel.Results), "Results too"),
                    }),
                new SettingItem("", "What is sent to Google",
                    "What you say, type and paste, and the SQL in the editor, go to Google's Gemini API. " +
                    "On a free key Google may use them to improve its products and people may read them; on a key from a billed project it does not.",
                    Kind: SettingKind.Note),
            }),
        new SettingSection("SQL Search", "Find names and code across a server: Didyma › SQL Search.",
            "M7 2.5a4.5 4.5 0 1 0 0 9a4.5 4.5 0 1 0 0-9z M10.2 10.2l3.3 3.3", new[]
            {
                new SettingItem(nameof(DidymaSettings.SqlSearchIndexOnConnect), "Index procedure and view code when you connect",
                    "In the background, two databases at a time; afterwards only what changed is read again. Stored in %LOCALAPPDATA%\\Didyma\\catalog\\code when catalogs are kept on disk."),
                new SettingItem(nameof(DidymaSettings.SqlSearchIncludeJobs), "Include SQL Agent job steps", "Skipped when the login cannot read msdb's jobs."),
                new SettingItem(nameof(DidymaSettings.SqlSearchPerDatabaseLimit), "Results per database before Show all", null, Kind: SettingKind.Number, Unit: "results"),
            }),
        new SettingSection("Results grid", "The bar of totals under each grid.",
            "M2.5 3.5h11v9h-11z M2.5 7h11 M6.5 3.5v9", new[]
            {
                new SettingItem(nameof(DidymaSettings.AggregatesBar), "Show the SUM, AVG, COUNT bar", "Always: under every results grid; with nothing selected it says what to select.",
                    Kind: SettingKind.Choice, Choices: new[] { ("Always", "Always"), ("MultipleCells", "With several cells"), ("Never", "Never") }),
                new SettingItem(nameof(DidymaSettings.AggregatesDecimals), "Most decimals shown", "Trailing zeros are dropped; halves round away from zero, as ROUND does.", Kind: SettingKind.Number, Unit: "decimals"),
            }),
    };

    /// <summary>The last page: its settings, above what Didyma says about itself.</summary>
    public static SettingSection About { get; } = new("About", "Didyma is open source under the MIT license.",
        "M8 2.5a5.5 5.5 0 1 0 0 11a5.5 5.5 0 1 0 0-11z M8 7.3v3.7 M8 5v.4", new[]
        {
            new SettingItem(nameof(DidymaSettings.Updates), "When there is a new version",
                "Didyma asks GitHub once a day which version is the newest, and sends nothing about you or your servers.",
                Kind: SettingKind.Choice, Choices: new[]
                {
                    (nameof(UpdateMode.Notify), "Tell me"),
                    (nameof(UpdateMode.Automatic), "Install it when I close SSMS"),
                    (nameof(UpdateMode.Off), "Never look"),
                }),
        });
}
