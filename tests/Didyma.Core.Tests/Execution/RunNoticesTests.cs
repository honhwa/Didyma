using System;
using Didyma.Core.Execution;
using Xunit;

namespace Didyma.Core.Tests.Execution;

public class RunNoticesTests
{
    [Theory]
    [InlineData(1, "1 transaction still open")]
    [InlineData(2, "2 transactions still open")]
    public void Counts_open_transactions(int count, string expected) => Assert.Equal(expected, RunNotices.OpenTransactions(count));

    [Theory]
    [InlineData(12, "Success", "Query finished in 12 s")]
    [InlineData(83, "Failure", "Query failed after 1 min 23 s")]
    [InlineData(83, "Halted", "Query failed after 1 min 23 s")]
    [InlineData(3725, "Success, Failure", "Query finished with errors in 1 h 02 min")]
    [InlineData(40, "Cancel", "Query was cancelled after 40 s")]
    [InlineData(40, "Success, Cancel", "Query was cancelled after 40 s")]
    public void Describes_the_outcome_and_duration(int seconds, string result, string expected) =>
        Assert.Equal(expected, RunNotices.Finished(TimeSpan.FromSeconds(seconds), result));
}
