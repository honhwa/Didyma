using System;
using System.Collections.Generic;
using System.Linq;

namespace Didyma.Core.Search;

/// <summary>How a failed read of a database's code (or of msdb's job steps) is treated.</summary>
public static class CodeIndexErrors
{
    // Permission denied on an object or column (229, 230), in the database (262, 297, 300), or no access to it under this login (916).
    private static readonly HashSet<int> Denials = new() { 229, 230, 262, 297, 300, 916 };

    // The database cannot be opened (4060) and so the login fails (18456).
    private static readonly HashSet<int> CannotOpen = new() { 4060, 18456 };

    private static readonly TimeSpan[] Backoff = { TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15) };

    /// <summary>
    /// Whether any of these SQL error numbers means the login may not read it. A database that
    /// cannot be opened counts only for msdb (a login with no access to the job steps); a user
    /// database that is restoring, offline or single-user comes back, so there it is a failure.
    /// </summary>
    public static bool IsDenied(IEnumerable<int> errorNumbers, bool msdb) =>
        errorNumbers.Any(n => Denials.Contains(n) || msdb && CannotOpen.Contains(n));

    /// <summary>How long to wait before trying again after this many failures in a row: 1 minute, then 5, then 15.</summary>
    public static TimeSpan RetryAfter(int failures) => Backoff[Math.Max(0, Math.Min(Backoff.Length, failures) - 1)];
}
