using System;
using Didyma.Core.Assistant;
using Xunit;

namespace Didyma.Core.Tests.Assistant;

public class AssistantPromptTests
{
    private static readonly DateTime Today = new(2026, 12, 18);

    [Fact]
    public void Carries_the_date_in_ISO_form()
    {
        var text = AssistantPrompt.Build(new AssistantOptions(AssistantDataLevel.NamesAndChecks, AssistantRunMode.AskEveryTime), Today, voice: false);

        Assert.Contains("2026-12-18", text);
    }

    [Fact]
    public void Tells_the_model_to_look_up_names_first()
    {
        var text = AssistantPrompt.Build(new AssistantOptions(AssistantDataLevel.NamesAndChecks, AssistantRunMode.AskEveryTime), Today, voice: false);

        Assert.Contains("find_objects", text);
        Assert.Contains("never invent", text);
    }

    [Fact]
    public void Names_only_says_it_cannot_see_data()
    {
        var text = AssistantPrompt.Build(new AssistantOptions(AssistantDataLevel.NamesOnly, AssistantRunMode.AskEveryTime), Today, voice: false);

        Assert.Contains("cannot see any data", text);
    }

    [Fact]
    public void Results_level_mentions_reading_result_rows()
    {
        var text = AssistantPrompt.Build(new AssistantOptions(AssistantDataLevel.Results, AssistantRunMode.AskEveryTime), Today, voice: false);

        Assert.Contains("first rows of results", text);
    }

    [Fact]
    public void Write_only_says_it_never_runs_queries()
    {
        var text = AssistantPrompt.Build(new AssistantOptions(AssistantDataLevel.NamesAndChecks, AssistantRunMode.WriteOnly), Today, voice: false);

        Assert.Contains("never runs queries", text);
    }

    [Fact]
    public void Voice_adds_short_spoken_answers_and_never_reading_SQL_aloud()
    {
        var text = AssistantPrompt.Build(new AssistantOptions(AssistantDataLevel.NamesAndChecks, AssistantRunMode.AskEveryTime), Today, voice: true);

        Assert.Contains("one or two short sentences", text);
        Assert.Contains("never read SQL aloud", text);
    }
}
