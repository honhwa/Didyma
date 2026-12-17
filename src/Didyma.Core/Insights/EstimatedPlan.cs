using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Didyma.Core.Insights;

/// <summary>
/// The estimated plan of a script, compiled with SET SHOWPLAN_XML ON: SQL Server compiles each
/// batch and returns its plan without running anything.
/// </summary>
public static class EstimatedPlan
{
    // shortcut: a GO inside a block comment or a string also splits; use the tokenizer's batches if that bites.
    private static readonly Regex Go = new(@"^[ \t]*GO(?:[ \t]+\d+)?[ \t]*(?:--[^\r\n]*)?\r?$", RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant);

    /// <summary>The script's batches (GO on a line of its own separates them), blank ones left out.</summary>
    public static IReadOnlyList<string> Batches(string script) =>
        Go.Split(script).Where(b => b.Trim().Length > 0).ToList();

    /// <summary>
    /// One showplan document per batch. The connection must be Didyma's own: it is left with
    /// these SET options, so it should not go back to a pool. ANSI_NULLS, QUOTED_IDENTIFIER and
    /// ARITHABORT are set as the query window has them, since they change plans.
    /// </summary>
    public static async Task<IReadOnlyList<string>> ReadAsync(DbConnection connection, IReadOnlyList<string> batches,
        bool ansiNulls, bool quotedIdentifier, bool arithAbort, int timeoutSeconds, CancellationToken cancellationToken)
    {
        static string On(bool on) => on ? "ON" : "OFF";
        await ExecAsync(connection, $"SET ANSI_NULLS {On(ansiNulls)}; SET QUOTED_IDENTIFIER {On(quotedIdentifier)}; SET ARITHABORT {On(arithAbort)};", timeoutSeconds, cancellationToken).ConfigureAwait(false);
        // Alone in its batch, as SQL Server requires.
        await ExecAsync(connection, "SET SHOWPLAN_XML ON;", timeoutSeconds, cancellationToken).ConfigureAwait(false);
        try
        {
            var plans = new List<string>();
            foreach (var batch in batches)
            {
                using var command = connection.CreateCommand();
                command.CommandText = batch;
                command.CommandTimeout = timeoutSeconds;
                using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                do
                {
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) plans.Add(reader.GetString(0));
                }
                while (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false));
            }

            return plans;
        }
        finally
        {
            await ExecAsync(connection, "SET SHOWPLAN_XML OFF;", timeoutSeconds, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static async Task ExecAsync(DbConnection connection, string sql, int timeoutSeconds, CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = timeoutSeconds;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
