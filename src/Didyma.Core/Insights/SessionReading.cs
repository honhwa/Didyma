using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;

namespace Didyma.Core.Insights;

/// <summary>
/// One reading of a session's cumulative counters (sys.dm_exec_sessions) and waits
/// (sys.dm_exec_session_wait_stats, SQL Server 2016 and later), plus what else its row says.
/// </summary>
/// <param name="LoginTime">With <paramref name="SessionId"/>, tells a new session that reuses an id from the old one.</param>
/// <param name="WaitsMs">Wait time by wait type; empty when the server has no per-session waits.</param>
public sealed record SessionReading(int SessionId, DateTime LoginTime, long CpuMs, long LogicalReads, long PhysicalReads, long Writes,
    int OpenTransactions, bool AnsiNulls, bool QuotedIdentifier, bool ArithAbort, IReadOnlyDictionary<string, long> WaitsMs)
{
    // Columns read by both queries, in this order.
    private const string Columns = "session_id, login_time, cpu_time, logical_reads, reads, writes, open_transaction_count, ansi_nulls, quoted_identifier, arithabort";

    /// <summary>
    /// Another session's counters, by its id, on a connection of Didyma's own. Seeing another
    /// session takes VIEW SERVER STATE (VIEW SERVER PERFORMANCE STATE on SQL Server 2022 and later).
    /// </summary>
    public const string OtherSessionSql =
        "SELECT " + Columns + " FROM sys.dm_exec_sessions WHERE session_id = @session;\n" +
        "IF OBJECT_ID('sys.dm_exec_session_wait_stats') IS NOT NULL\n" +
        "    EXEC sp_executesql N'SELECT wait_type, wait_time_ms FROM sys.dm_exec_session_wait_stats WHERE session_id = @session AND wait_time_ms > 0;', N'@session int', @session;";

    /// <summary>
    /// The connection's own session, which every login may see. Run on a query window's own
    /// connection between runs, so it must never fail nor change the session: under
    /// IMPLICIT_TRANSACTIONS a SELECT from a view would open a transaction, so it then reads
    /// only @@TRANCOUNT.
    /// </summary>
    public const string OwnSessionSql =
        "IF @@OPTIONS & 2 = 0\n" +
        "BEGIN\n" +
        "    SELECT " + Columns + " FROM sys.dm_exec_sessions WHERE session_id = @@SPID;\n" +
        "    IF OBJECT_ID('sys.dm_exec_session_wait_stats') IS NOT NULL\n" +
        "        EXEC (N'SELECT wait_type, wait_time_ms FROM sys.dm_exec_session_wait_stats WHERE session_id = @@SPID AND wait_time_ms > 0;');\n" +
        "END\n" +
        "ELSE\n" +
        "    SELECT CAST(@@TRANCOUNT AS int) AS open_transaction_count;";

    /// <summary>
    /// Reads session <paramref name="sessionId"/>, or with null the connection's own session.
    /// Null when the session is not visible (no permission, or gone); a reading with only
    /// <see cref="OpenTransactions"/> set when IMPLICIT_TRANSACTIONS kept it from reading more
    /// (see <see cref="IsPartial"/>).
    /// </summary>
    public static async Task<SessionReading?> ReadAsync(DbConnection connection, int? sessionId, int timeoutSeconds, CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sessionId is null ? OwnSessionSql : OtherSessionSql;
        command.CommandTimeout = timeoutSeconds;
        if (sessionId is { } id)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = "@session";
            parameter.Value = id;
            command.Parameters.Add(parameter);
        }

        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
        if (reader.FieldCount == 1) return Partial(reader.GetInt32(0));

        var reading = new SessionReading(Convert.ToInt32(reader.GetValue(0)), reader.GetDateTime(1), Convert.ToInt64(reader.GetValue(2)),
            reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5), reader.GetInt32(6), reader.GetBoolean(7), reader.GetBoolean(8), reader.GetBoolean(9),
            new Dictionary<string, long>(StringComparer.Ordinal));
        var waits = (Dictionary<string, long>)reading.WaitsMs;
        if (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                waits[reader.GetString(0)] = reader.GetInt64(1);
            }
        }

        return reading;
    }

    /// <summary>Only the open transactions are known (the session had IMPLICIT_TRANSACTIONS on).</summary>
    public bool IsPartial => SessionId == 0;

    internal static SessionReading Partial(int openTransactions) =>
        new(0, default, 0, 0, 0, 0, openTransactions, true, true, true, new Dictionary<string, long>());
}
