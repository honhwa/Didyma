using System;
using System.Globalization;
using System.Linq;
using System.Reflection;
using Didyma.Core.Assistant;
using Didyma.Core.Completion;

namespace Didyma.Core.Settings;

/// <summary>
/// Everything the user can switch on the Didyma options page. Stored as "Name=value" lines; a
/// line that is unknown or does not parse keeps its default, so an old or hand-edited file never
/// stops SSMS from starting.
/// </summary>
public sealed class DidymaSettings
{
    private int _historyDays = 90;
    private int _listWidth = 380;
    private int _listRows = 12;
    private int _listZoom = 100;
    private int _aggregatesDecimals = 6;
    private int _longRunSeconds = 10;
    private int _autosaveSeconds = 30;
    private int _sqlSearchPerDatabaseLimit = 500;

    public bool Completion { get; set; } = true;
    public bool OpenOnSpace { get; set; } = true;
    public bool LineStartSnippets { get; set; } = true;
    public bool SignatureHelp { get; set; } = true;
    public bool AutoAlias { get; set; } = true;
    public bool UpperCaseAlias { get; set; } = true;
    public bool AliasWithAs { get; set; } = true;
    public bool JoinsByNaming { get; set; } = true;
    public bool LinkedServers { get; set; } = true;
    public bool QualifyColumns { get; set; } = true;
    public bool QualifyOnlyAmbiguous { get; set; }
    public bool DotAfterContainer { get; set; } = true;
    public bool AddNoLock { get; set; }

    /// <summary>A tag beside columns with a sensitivity classification in the completion list.</summary>
    public bool ClassificationMarkers { get; set; } = true;

    /// <summary>The user's own aliases, "pattern=alias; ..."; see <see cref="Completion.AliasRules"/>.</summary>
    public string AliasRules { get; set; } = "";

    public bool TabStar { get; set; } = true;
    public bool TabInsert { get; set; } = true;
    public bool TabSnippets { get; set; } = true;
    public bool TabExec { get; set; } = true;
    public bool TabHint { get; set; } = true;

    public bool PrefetchDatabases { get; set; } = true;
    public bool DiskCache { get; set; } = true;

    public bool RecordHistory { get; set; } = true;
    public int HistoryDays { get => _historyDays; set => _historyDays = Math.Max(1, value); }
    public bool WatchClipboard { get; set; } = true;

    /// <summary>The completion list's size, as the user last dragged it.</summary>
    public int ListWidth { get => _listWidth; set => _listWidth = Math.Max(240, Math.Min(1200, value)); }
    public int ListRows { get => _listRows; set => _listRows = Math.Max(4, Math.Min(40, value)); }

    /// <summary>The list's own size in percent, whatever the editor's zoom; Ctrl+wheel over the list changes it.</summary>
    public int ListZoom { get => _listZoom; set => _listZoom = Math.Max(60, Math.Min(300, value)); }

    /// <summary>Scale the list with the editor's zoom instead of keeping ListZoom.</summary>
    public bool ListFollowsZoom { get; set; }
    /// <summary>When the results grid shows the SUM / AVG / COUNT bar.</summary>
    public AggregatesBarMode AggregatesBar { get; set; } = AggregatesBarMode.Always;
    /// <summary>The most decimals the bar shows; trailing zeros are dropped.</summary>
    public int AggregatesDecimals { get => _aggregatesDecimals; set => _aggregatesDecimals = Math.Max(0, Math.Min(10, value)); }
    public bool WarnDangerousStatements { get; set; } = true;
    public bool WarnOnlyInProduction { get; set; }
    public bool EnvironmentBar { get; set; } = true;
    public bool OpenTransactionNotice { get; set; } = true;
    public bool LongRunNotice { get; set; } = true;
    public int LongRunSeconds { get => _longRunSeconds; set => _longRunSeconds = Math.Max(1, value); }

    /// <summary>Server/database patterns and their environment; the format is in <see cref="Safety.EnvironmentRules"/>.</summary>
    public string Environments { get; set; } = "*prod*=Production; *test*=Test; *dev*=Development";
    public bool HighlightOccurrences { get; set; } = true;
    public bool HighlightPairs { get; set; } = true;
    public bool HoverInfo { get; set; } = true;
    public bool NamedRegions { get; set; } = true;

    /// <summary>After each run, read what it cost (CPU, reads, waits) from the window's session.</summary>
    public bool InsightsRunCost { get; set; } = true;

    /// <summary>Show the run's cost as one line in the SSMS status bar.</summary>
    public bool InsightsStatusBar { get; set; } = true;

    public bool AutosaveQueries { get; set; } = true;
    public int AutosaveSeconds { get => _autosaveSeconds; set => _autosaveSeconds = Math.Max(5, Math.Min(3600, value)); }
    public bool OfferRestoreAfterCrash { get; set; } = true;

    /// <summary>The Gemini model for the live voice session.</summary>
    public string AssistantVoiceModel { get; set; } = "gemini-3.8-live";
    /// <summary>The Gemini model for typed questions.</summary>
    public string AssistantTextModel { get; set; } = "gemini-3.8-flash";
    /// <summary>The voice's name; empty uses the model's default voice.</summary>
    public string AssistantVoice { get; set; } = "";
    /// <summary>Whether the assistant answers out loud.</summary>
    public bool AssistantSpeak { get; set; } = true;
    /// <summary>How much of the workspace the assistant may read.</summary>
    public AssistantDataLevel AssistantData { get; set; } = AssistantDataLevel.NamesAndChecks;
    /// <summary>When the assistant may run a statement.</summary>
    public AssistantRunMode AssistantRunMode { get; set; } = AssistantRunMode.AskEveryTime;

    /// <summary>Index a server's code in the background the first time a query window connects to it.</summary>
    public bool SqlSearchIndexOnConnect { get; set; } = true;
    /// <summary>Index and search SQL Agent job steps too.</summary>
    public bool SqlSearchIncludeJobs { get; set; } = true;
    /// <summary>SQL Search's results per database before "Show all".</summary>
    public int SqlSearchPerDatabaseLimit { get => _sqlSearchPerDatabaseLimit; set => _sqlSearchPerDatabaseLimit = Math.Max(50, Math.Min(100000, value)); }

    public UpdateMode Updates { get; set; } = UpdateMode.Notify;

    /// <summary>The version that ran last, to say so once after an update; empty before the first run.</summary>
    public string LastVersion { get; set; } = "";

    /// <summary>The Didyma toolbar was shown on the first start; from then on it stays as the user leaves it.</summary>
    public bool ToolbarShown { get; set; }

    public CompletionOptions CompletionOptions => new(AutoAlias, UpperCaseAlias, AliasWithAs, JoinsByNaming, LinkedServers, QualifyColumns, DotAfterContainer, AddNoLock, AliasRules, QualifyOnlyAmbiguous);
    public TabOptions TabOptions => new(TabStar, TabInsert, TabSnippets, TabExec);
    /// <summary>The data level and run mode as the assistant's tools read them.</summary>
    public AssistantOptions AssistantOptions => new(AssistantData, AssistantRunMode);

    public DidymaSettings Clone() => (DidymaSettings)MemberwiseClone();

    private static readonly PropertyInfo[] Stored = typeof(DidymaSettings).GetProperties().Where(p => p.CanWrite).ToArray();

    public static DidymaSettings Parse(string text)
    {
        var settings = new DidymaSettings();
        foreach (var line in text.Split('\n'))
        {
            var equals = line.IndexOf('=');
            if (equals <= 0) continue;
            var property = Stored.FirstOrDefault(p => p.Name.Equals(line.Substring(0, equals).Trim(), StringComparison.OrdinalIgnoreCase));
            var value = line.Substring(equals + 1).Trim();
            if (property?.PropertyType == typeof(bool) && bool.TryParse(value, out var flag)) property.SetValue(settings, flag);
            if (property?.PropertyType == typeof(int) && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)) property.SetValue(settings, number);
            if (property?.PropertyType.IsEnum == true && Enum.GetNames(property.PropertyType).FirstOrDefault(n => n.Equals(value, StringComparison.OrdinalIgnoreCase)) is { } name)
            {
                property.SetValue(settings, Enum.Parse(property.PropertyType, name));
            }
            if (property?.PropertyType == typeof(string)) property.SetValue(settings, value);
        }

        return settings;
    }

    public string ToText() =>
        string.Concat(Stored.Select(p => p.Name + "=" + Convert.ToString(p.GetValue(this), CultureInfo.InvariantCulture) + "\n"));
}
