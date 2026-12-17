using System;
using System.Collections.Generic;
using System.Globalization;
using Didyma.Core.Insights;
using Xunit;

namespace Didyma.Core.Tests.Insights;

public class RunCostTests
{
    private static readonly DateTime Login = new(2026, 12, 17, 9, 0, 0);

    private static SessionReading Reading(long cpu, long reads, Dictionary<string, long>? waits = null, int session = 61, DateTime? login = null) =>
        new(session, login ?? Login, cpu, reads, reads / 10, 4, 0, true, true, true, waits ?? new Dictionary<string, long>());

    [Fact]
    public void The_run_is_the_difference_of_its_session_before_and_after()
    {
        var before = Reading(1000, 5000, new() { ["PAGEIOLATCH_SH"] = 100, ["ASYNC_NETWORK_IO"] = 7 });
        var after = Reading(1840, 50210, new() { ["PAGEIOLATCH_SH"] = 920, ["ASYNC_NETWORK_IO"] = 7, ["SOS_SCHEDULER_YIELD"] = 30, ["MEMORY_ALLOCATION_EXT"] = 49 });

        var cost = RunCost.Between(before, after, TimeSpan.FromMilliseconds(2140), 1204);

        Assert.Equal((840L, 45210L, 4521L, 0L), (cost.CpuMs!.Value, cost.LogicalReads!.Value, cost.PhysicalReads!.Value, cost.Writes!.Value));
        Assert.Equal(new[] { new KeyValuePair<string, long>("PAGEIOLATCH_SH", 820), new KeyValuePair<string, long>("SOS_SCHEDULER_YIELD", 30) }, cost.Waits);
        Assert.Equal("2.1 s · CPU 840 ms · 45,210 reads (353 MB) · waits PAGEIOLATCH_SH 820 ms, SOS_SCHEDULER_YIELD 30 ms", cost.Summary(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Another_session_or_a_missing_reading_leaves_only_the_time_and_says_why()
    {
        var reconnected = RunCost.Between(Reading(10, 10), Reading(20, 20, login: Login.AddMinutes(5)), TimeSpan.FromSeconds(75), 3, "CPU and reads from the next run on");
        Assert.False(reconnected.HasCounters);
        Assert.Equal("1 min 15 s · CPU and reads from the next run on", reconnected.Summary(CultureInfo.InvariantCulture));

        Assert.False(RunCost.Between(null, Reading(1, 1), TimeSpan.Zero, null).HasCounters);
        Assert.False(RunCost.Between(Reading(1, 1), SessionReading.Partial(1), TimeSpan.Zero, null).HasCounters);
    }

    [Theory]
    [InlineData(450, "450 ms")]
    [InlineData(2140, "2.1 s")]
    [InlineData(42_000, "42 s")]
    [InlineData(3_725_000, "62 min 05 s")]
    public void Durations(long ms, string text) => Assert.Equal(text, RunCost.Duration(TimeSpan.FromMilliseconds(ms), CultureInfo.InvariantCulture));
}
