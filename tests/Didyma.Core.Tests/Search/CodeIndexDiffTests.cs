using System;
using System.Linq;
using Didyma.Core.Search;
using Xunit;

namespace Didyma.Core.Tests.Search;

public class CodeIndexDiffTests
{
    [Fact]
    public void New_changed_removed_and_unchanged_are_classified()
    {
        var modified = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var cached = new CodeIndex("AeroOps", new[]
        {
            new CodeObject(1, "AeroOps", "ops", "GetFlightLegs", CodeKind.Procedure, null, "...", modified),
            new CodeObject(2, "AeroOps", "crm", "GetBookings", CodeKind.Procedure, null, "...", modified),
            new CodeObject(3, "AeroOps", "crm", "GetPassengers", CodeKind.Procedure, null, "...", modified),
        }, modified, CodeIndexSerializer.FormatVersion);

        var current = new (long Id, DateTime Modified)[]
        {
            (1, modified),                // unchanged
            (2, modified.AddMinutes(1)),  // changed modify_date
            (4, modified),                // new
            // 3 is absent: removed
        };

        var (changed, removed) = CodeIndexDiff.Compare(cached, current);

        Assert.Equal(new long[] { 2, 4 }, changed.OrderBy(id => id));
        Assert.Equal(new long[] { 3 }, removed);
    }

    [Fact]
    public void Nothing_changed_when_every_id_and_modify_date_match()
    {
        var modified = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var cached = new CodeIndex("AeroOps", new[]
        {
            new CodeObject(1, "AeroOps", "ops", "GetFlightLegs", CodeKind.Procedure, null, "...", modified),
        }, modified, CodeIndexSerializer.FormatVersion);

        var (changed, removed) = CodeIndexDiff.Compare(cached, new (long Id, DateTime Modified)[] { (1, modified) });

        Assert.Empty(changed);
        Assert.Empty(removed);
    }

    [Fact]
    public void An_id_cached_twice_does_not_stop_the_comparison()
    {
        var modified = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var leg = new CodeObject(1, "AeroOps", "ops", "GetFlightLegs", CodeKind.Procedure, null, "...", modified);

        var (changed, removed) = CodeIndexDiff.Compare(new CodeIndex("AeroOps", new[] { leg, leg }, modified, CodeIndexSerializer.FormatVersion), new (long Id, DateTime Modified)[] { (1, modified) });

        Assert.Empty(changed);
        Assert.Empty(removed);
    }

    [Fact]
    public void Objects_without_code_are_read_again_only_when_asked()
    {
        var modified = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var cached = new CodeIndex("AeroOps", new[]
        {
            new CodeObject(1, "AeroOps", "ops", "GetFlightLegs", CodeKind.Procedure, null, "...", modified),
            new CodeObject(2, "AeroOps", "crm", "GetBookings", CodeKind.Procedure, null, null, modified),
        }, modified, CodeIndexSerializer.FormatVersion);
        var current = new (long Id, DateTime Modified)[] { (1, modified), (2, modified) };

        Assert.Empty(CodeIndexDiff.Compare(cached, current).Changed);
        Assert.Equal(2, Assert.Single(CodeIndexDiff.Compare(cached, current, hiddenToo: true).Changed));
    }
}
