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
    public void Acts_as_an_agent_and_asks_only_between_equal_candidates()
    {
        var text = AssistantPrompt.Build(new AssistantOptions(AssistantDataLevel.NamesAndChecks, AssistantRunMode.AskEveryTime), Today, voice: false);

        Assert.Contains("pick the clear best match yourself without asking", text);
        Assert.Contains("only when two candidates are genuinely equally likely", text);
        Assert.Contains("ask briefly whether to run it", text);
        Assert.Contains("run: true", text);
    }

    [Fact]
    public void Maps_names_garbled_by_speech_to_real_names()
    {
        var text = AssistantPrompt.Build(new AssistantOptions(AssistantDataLevel.NamesOnly, AssistantRunMode.WriteOnly), Today, voice: true);

        Assert.Contains("Speech recognition often garbles names", text);
        Assert.Contains("closest real name", text);
        Assert.Contains("list_databases", text);
    }

    [Fact]
    public void Explains_replace_all_and_clearing_the_window()
    {
        var text = AssistantPrompt.Build(new AssistantOptions(AssistantDataLevel.NamesAndChecks, AssistantRunMode.AskEveryTime), Today, voice: false);

        Assert.Contains("replace_all the whole text", text);
        Assert.Contains("empty sql clears the window", text);
    }

    [Fact]
    public void Write_only_does_not_offer_to_run()
    {
        var text = AssistantPrompt.Build(new AssistantOptions(AssistantDataLevel.NamesAndChecks, AssistantRunMode.WriteOnly), Today, voice: false);

        Assert.DoesNotContain("whether to run it", text);
        Assert.DoesNotContain("run_pending,", text);
    }

    [Fact]
    public void Keeps_every_safety_statement()
    {
        var text = AssistantPrompt.Build(new AssistantOptions(AssistantDataLevel.NamesAndChecks, AssistantRunMode.AskEveryTime), Today, voice: false);

        Assert.Contains("Never tell the user a query ran unless the tool result says it ran", text);
        Assert.Contains("Never write a statement that changes data", text);
        Assert.Contains("written, not run", text);
        Assert.Contains("call run_pending only after they say yes", text);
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
