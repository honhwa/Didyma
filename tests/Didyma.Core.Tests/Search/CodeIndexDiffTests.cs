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
}
