using System;

namespace Didyma.Core.Execution;

/// <summary>The words Didyma uses about a finished run.</summary>
public static class RunNotices
{
    public static string OpenTransactions(int count) =>
        count == 1 ? "1 transaction still open" : $"{count} transactions still open";

    /// <param name="result">SSMS's ScriptExecutionResult as text: Success, Failure, Cancel, Halted, or several joined by commas.</param>
    public static string Finished(TimeSpan elapsed, string result)
    {
        var failed = Has(result, "Failure") || Has(result, "Halted");
        var verb = Has(result, "Cancel") ? "was cancelled after"
            : failed && Has(result, "Success") ? "finished with errors in"
            : failed ? "failed after"
            : "finished in";
        return $"Query {verb} {Duration(elapsed)}";
    }

    public static string Duration(TimeSpan elapsed) =>
        elapsed.TotalHours >= 1 ? $"{(int)elapsed.TotalHours} h {elapsed.Minutes:00} min"
        : elapsed.TotalMinutes >= 1 ? $"{(int)elapsed.TotalMinutes} min {elapsed.Seconds:00} s"
        : $"{Math.Max(0, (int)elapsed.TotalSeconds)} s";

    private static bool Has(string result, string flag) => result.IndexOf(flag, StringComparison.OrdinalIgnoreCase) >= 0;
}
