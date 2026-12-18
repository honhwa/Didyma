using System.Linq;
using Didyma.Core.Assistant;
using Didyma.Core.Settings;
using Xunit;

namespace Didyma.Core.Tests.Assistant;

public class AssistantSettingsTests
{
    [Fact]
    public void Defaults_match_the_spec()
    {
        var settings = new DidymaSettings();

        Assert.Equal("gemini-3.8-live", settings.AssistantVoiceModel);
        Assert.Equal("gemini-3.8-flash", settings.AssistantTextModel);
        Assert.Equal(AssistantDataLevel.NamesAndChecks, settings.AssistantData);
        Assert.Equal(AssistantRunMode.AskEveryTime, settings.AssistantRunMode);
        Assert.True(settings.AssistantSpeak);
    }

    [Fact]
    public void Assistant_settings_round_trip_through_the_file()
    {
        var settings = new DidymaSettings
        {
            AssistantData = AssistantDataLevel.Results,
            AssistantRunMode = AssistantRunMode.WriteOnly,
            AssistantTextModel = "gemini-4-flash",
        };

        var back = DidymaSettings.Parse(settings.ToText());

        Assert.Equal(AssistantDataLevel.Results, back.AssistantData);
        Assert.Equal(AssistantRunMode.WriteOnly, back.AssistantRunMode);
        Assert.Equal("gemini-4-flash", back.AssistantTextModel);
    }

    [Fact]
    public void Settings_text_never_has_a_key_line() =>
        Assert.DoesNotContain("Key", new DidymaSettings().ToText().Split('\n').Select(l => l.Split('=')[0]));

    [Fact]
    public void Options_follow_the_data_level_and_run_mode_settings()
    {
        var settings = new DidymaSettings { AssistantData = AssistantDataLevel.NamesOnly, AssistantRunMode = AssistantRunMode.AskOnProduction };

        Assert.Equal(new AssistantOptions(AssistantDataLevel.NamesOnly, AssistantRunMode.AskOnProduction), settings.AssistantOptions);
    }

    [Fact]
    public void Data_level_and_run_mode_take_names_and_fall_back_to_defaults()
    {
        var settings = DidymaSettings.Parse("AssistantData=3\nAssistantRunMode=sometimes\n");

        Assert.Equal(AssistantDataLevel.NamesAndChecks, settings.AssistantData);
        Assert.Equal(AssistantRunMode.AskEveryTime, settings.AssistantRunMode);
    }
}
