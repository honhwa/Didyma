using System;
using Didyma.Core.Search;
using Xunit;

namespace Didyma.Core.Tests.Search;

public class CodeIndexErrorsTests
{
    [Theory]
    [InlineData(229, false, true)]   // SELECT permission denied
    [InlineData(230, false, true)]   // column permission denied
    [InlineData(262, false, true)]   // permission denied in the database
    [InlineData(297, false, true)]   // the user has no permission
    [InlineData(300, false, true)]   // VIEW ... permission denied
    [InlineData(916, false, true)]   // no access to the database under this login
    [InlineData(4060, false, false)] // cannot open: a database restoring, offline or single-user comes back
    [InlineData(18456, false, false)]
    [InlineData(4060, true, true)]   // msdb the login cannot open: no jobs for this login
    [InlineData(18456, true, true)]
    [InlineData(-2, false, false)]   // timeout
    [InlineData(-2, true, false)]
    [InlineData(1205, false, false)] // deadlock victim
    public void Permission_errors_are_denials_and_cannot_open_only_for_msdb(int number, bool msdb, bool denied)
    {
        Assert.Equal(denied, CodeIndexErrors.IsDenied(new[] { number }, msdb));
    }

    [Fact]
    public void Any_permission_error_among_several_is_a_denial()
    {
        Assert.True(CodeIndexErrors.IsDenied(new[] { 3701, 229 }, msdb: false));
        Assert.False(CodeIndexErrors.IsDenied(new[] { 4060, 18456 }, msdb: false));
        Assert.False(CodeIndexErrors.IsDenied(Array.Empty<int>(), msdb: true));
    }

    [Fact]
    public void Failures_in_a_row_wait_one_then_five_then_fifteen_minutes()
    {
        Assert.Equal(TimeSpan.FromMinutes(1), CodeIndexErrors.RetryAfter(1));
        Assert.Equal(TimeSpan.FromMinutes(5), CodeIndexErrors.RetryAfter(2));
        Assert.Equal(TimeSpan.FromMinutes(15), CodeIndexErrors.RetryAfter(3));
        Assert.Equal(TimeSpan.FromMinutes(15), CodeIndexErrors.RetryAfter(40));
    }
}
