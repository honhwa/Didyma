using System;

namespace Didyma.Ssms;

internal static class PackageIds
{
    public const string DisplayName = "Didyma";
    public const string Description = "Fast, open-source SQL completion for SSMS 22.";

    public const string PackageGuidString = "1eb4228d-cee6-4c7f-9684-6948d5d0afa3";
    public const string CommandSetGuidString = "2e6ce6b6-8a40-4aac-9166-4d37486ca5ba";
    public const string OutputPaneGuidString = "7397b514-b26b-4f20-991b-a3580f726a86";

    public static readonly Guid CommandSet = new(CommandSetGuidString);

    /// <summary>Command ids; must match DidymaPackage.vsct.</summary>
    public const int RefreshCatalogCommandId = 0x0100;
    public const int OpenSnippetsCommandId = 0x0101;
    public const int QueryHistoryCommandId = 0x0102;
    public const int PocketCommandId = 0x0103;
    public const int OptionsCommandId = 0x0104;
    public const int UnwrapExecuteSqlCommandId = 0x0105;
    public const int GoToDefinitionCommandId = 0x0106;
    public const int AddSemicolonsCommandId = 0x0107;
    public const int FormatStatementCommandId = 0x0108;
    public const int ExpandWildcardsCommandId = 0x0109;
    public const int DocumentOutlineCommandId = 0x010A;
    /// <summary>Didyma > Query Insights and Analyze Plan.</summary>
    public const int QueryInsightsCommandId = 0x010B;
    public const int AnalyzePlanCommandId = 0x010C;
    /// <summary>Didyma > Assistant, and Talk to Assistant (Ctrl+Alt+Space).</summary>
    public const int AssistantCommandId = 0x010D;
    public const int AssistantTalkCommandId = 0x010E;
    /// <summary>Didyma > SQL Search (Ctrl+Alt+F), and Find in SQL Search on the query editor's right-click menu.</summary>
    public const int SqlSearchCommandId = 0x010F;
    public const int FindInSqlSearchCommandId = 0x0110;

    /// <summary>Results grid right-click > Didyma > Copy as.</summary>
    public const int CopyAsCsvCommandId = 0x0200;
    public const int CopyAsTsvCommandId = 0x0201;
    public const int CopyAsJsonCommandId = 0x0202;
    public const int CopyAsMarkdownCommandId = 0x0203;
    public const int CopyAsInListCommandId = 0x0204;
    public const int CopyAsInsertsCommandId = 0x0205;
    public const int CopyAsTempTableCommandId = 0x0206;

    /// <summary>Results grid right-click > Didyma > Find in Results; Ctrl+F on a grid runs it too.</summary>
    public const int FindInGridCommandId = 0x0207;
    public const int CopyAsXmlCommandId = 0x0208;
    public const int CopyAsHtmlCommandId = 0x0209;
    public const int CopyColumnNamesCommandId = 0x020A;
    public const int CopyColumnNamesAndTypesCommandId = 0x020B;
    public const int SaveSelectionAsCommandId = 0x020C;
    public const int CopyAsUpdatesCommandId = 0x020D;
    public const int CopyAsWhereInCommandId = 0x020E;
    public const int CopyAsWhereRowsCommandId = 0x020F;
    public const int ScriptInsertsToWindowCommandId = 0x0210;
    public const int ScriptTempTableToWindowCommandId = 0x0211;
    public const int ScriptUpdatesToWindowCommandId = 0x0212;
    public const int ScriptWhereInToWindowCommandId = 0x0213;
    public const int ScriptWhereRowsToWindowCommandId = 0x0214;
    public const int ViewCellCommandId = 0x0215;
    /// <summary>Results grid right-click > Didyma > Export to Excel and Send to #temp Table.</summary>
    public const int ExportToExcelCommandId = 0x0216;
    public const int SendToTempTableCommandId = 0x0217;
    /// <summary>Didyma > Reopen Closed Tab (Alt+Z) and Recently Closed.</summary>
    public const int ReopenClosedTabCommandId = 0x0300;
    public const int RecentlyClosedCommandId = 0x0301;
    /// <summary>Didyma > Navigate; handled by the SQL editor's own command filter (Editor/EditorCommandFilter).</summary>
    public const int JumpToMatchingKeywordCommandId = 0x0400;
    public const int SelectStatementCommandId = 0x0401;
    public const int PreviousStatementCommandId = 0x0402;
    public const int NextStatementCommandId = 0x0403;
    public const int ExecuteStatementCommandId = 0x0404;
    public const int RenameCommandId = 0x0405;
    public const int ExecuteToCaretCommandId = 0x0406;
    /// <summary>Didyma > Pick Columns.</summary>
    public const int PickColumnsCommandId = 0x0600;
    /// <summary>Didyma > Restore Last Session and Close Unmodified Query Windows.</summary>
    public const int RestoreLastSessionCommandId = 0x0500;
    public const int CloseUnmodifiedCommandId = 0x0501;
}
