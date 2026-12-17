namespace Didyma.Core.Completion;

/// <summary>The completion choices a user can change in Tools > Options > Didyma.</summary>
/// <param name="AutoAlias">Add an alias when a table is picked where SQL allows one.</param>
/// <param name="UpperCaseAlias">PV rather than pv.</param>
/// <param name="AliasWithAs">dbo.T AS T rather than dbo.T T.</param>
/// <param name="JoinsByNaming">Suggest joins from &lt;Table&gt;Id column names when there is no foreign key.</param>
/// <param name="LinkedServers">List linked servers and their databases.</param>
/// <param name="QualifyOnlyAmbiguous">With several tables, only a column that more than one of them has gets its alias.</param>
/// <param name="QualifyColumns">PV.Name rather than Name when the table has an alias.</param>
/// <param name="DotAfterContainer">A picked database, schema or linked server gets its dot and opens the list on its members.</param>
/// <param name="AddNoLock">Picked tables of a SELECT get WITH (NOLOCK).</param>
/// <param name="AliasRuleText">The user's alias rules; see <see cref="AliasRules"/>.</param>
public sealed record CompletionOptions(
    bool AutoAlias = true,
    bool UpperCaseAlias = true,
    bool AliasWithAs = true,
    bool JoinsByNaming = true,
    bool LinkedServers = true,
    bool QualifyColumns = true,
    bool DotAfterContainer = true,
    bool AddNoLock = false,
    string AliasRuleText = "",
    bool QualifyOnlyAmbiguous = false)
{
    private AliasRules? _rules;

    public static CompletionOptions Default { get; } = new();

    public AliasRules Rules => _rules ??= AliasRules.Parse(AliasRuleText);

    /// <summary>What goes between a table and its alias: " AS " or " ".</summary>
    public string AliasSeparator => AliasWithAs ? " AS " : " ";
}

/// <summary>What Tab expands, from Tools > Options > Didyma.</summary>
public sealed record TabOptions(bool Star = true, bool Insert = true, bool Snippets = true, bool Exec = true)
{
    public static TabOptions Default { get; } = new();
}
