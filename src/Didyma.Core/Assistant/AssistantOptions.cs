namespace Didyma.Core.Assistant;

/// <summary>How much of the workspace the assistant may read: names only, names and checks, or result rows.</summary>
public enum AssistantDataLevel
{
    NamesOnly = 1,
    NamesAndChecks = 2,
    Results = 3,
}

/// <summary>When the assistant may run a statement.</summary>
public enum AssistantRunMode
{
    AskEveryTime,
    AskOnProduction,
    WriteOnly,
}

/// <summary>The assistant's data level and run mode as the tools see them.</summary>
public sealed record AssistantOptions(AssistantDataLevel Data, AssistantRunMode RunMode);
