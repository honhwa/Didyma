using Didyma.Core.Settings;
using Xunit;

namespace Didyma.Core.Tests.Settings;

public class DidymaSettingsTests
{
    [Fact]
    public void Round_trips_through_text()
    {
        var settings = new DidymaSettings { AliasWithAs = false, TabHint = false, HistoryDays = 30 };
        var back = DidymaSettings.Parse(settings.ToText());
        Assert.Equal(settings.ToText(), back.ToText());
        Assert.False(back.AliasWithAs);
        Assert.Equal(30, back.HistoryDays);
        Assert.True(back.Completion);
    }

    [Fact]
    public void Text_settings_round_trip()
    {
        var settings = new DidymaSettings { Environments = "srv-01/Sales*=Test; *prod*=Production" };
        Assert.Equal("srv-01/Sales*=Test; *prod*=Production", DidymaSettings.Parse(settings.ToText()).Environments);
        Assert.Equal("", DidymaSettings.Parse("Environments=\n").Environments);
        Assert.Equal(new DidymaSettings().Environments, DidymaSettings.Parse("").Environments);
    }

    [Fact]
    public void Unknown_and_broken_lines_keep_defaults()
    {
        var settings = DidymaSettings.Parse("# comment\r\nNoSuchSetting=false\r\nCompletion=maybe\r\nhistorydays = -5\r\nUpperCaseAlias=False\r\n");
        Assert.True(settings.Completion);
        Assert.Equal(1, settings.HistoryDays);
        Assert.False(settings.UpperCaseAlias);
        Assert.False(settings.CompletionOptions.UpperCaseAlias);
    }

    [Fact]
    public void The_aggregates_bar_is_on_by_default_and_its_mode_round_trips()
    {
        Assert.Equal(AggregatesBarMode.Always, new DidymaSettings().AggregatesBar);

        var back = DidymaSettings.Parse(new DidymaSettings { AggregatesBar = AggregatesBarMode.MultipleCells, AggregatesDecimals = 2 }.ToText());

        Assert.Equal(AggregatesBarMode.MultipleCells, back.AggregatesBar);
        Assert.Equal(2, back.AggregatesDecimals);
    }

    [Theory]
    [InlineData("AggregatesBar=never", AggregatesBarMode.Never)]
    [InlineData("AggregatesBar=2", AggregatesBarMode.Always)]
    [InlineData("AggregatesBar=sometimes", AggregatesBarMode.Always)]
    public void The_aggregates_bar_mode_takes_names_only(string line, AggregatesBarMode mode)
    {
        Assert.Equal(mode, DidymaSettings.Parse(line).AggregatesBar);
    }

    [Fact]
    public void Decimals_stay_between_zero_and_ten()
    {
        Assert.Equal(10, DidymaSettings.Parse("AggregatesDecimals=50").AggregatesDecimals);
        Assert.Equal(0, DidymaSettings.Parse("AggregatesDecimals=-1").AggregatesDecimals);
    }

    [Fact]
    public void Autosave_is_on_every_thirty_seconds_and_never_more_often_than_five()
    {
        Assert.True(new DidymaSettings().AutosaveQueries);
        Assert.Equal(30, new DidymaSettings().AutosaveSeconds);
        Assert.Equal(5, DidymaSettings.Parse("AutosaveSeconds=1").AutosaveSeconds);
    }

    [Fact]
    public void Sql_search_indexes_on_connect_with_jobs_and_keeps_50_to_100000_results_per_database()
    {
        var settings = new DidymaSettings();
        Assert.True(settings.SqlSearchIndexOnConnect);
        Assert.True(settings.SqlSearchIncludeJobs);
        Assert.Equal(500, settings.SqlSearchPerDatabaseLimit);

        var back = DidymaSettings.Parse(new DidymaSettings { SqlSearchIndexOnConnect = false, SqlSearchIncludeJobs = false, SqlSearchPerDatabaseLimit = 2000 }.ToText());
        Assert.False(back.SqlSearchIndexOnConnect);
        Assert.False(back.SqlSearchIncludeJobs);
        Assert.Equal(2000, back.SqlSearchPerDatabaseLimit);

        Assert.Equal(50, DidymaSettings.Parse("SqlSearchPerDatabaseLimit=1").SqlSearchPerDatabaseLimit);
        Assert.Equal(100000, DidymaSettings.Parse("SqlSearchPerDatabaseLimit=5000000").SqlSearchPerDatabaseLimit);
    }
}
