using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Didyma.Core.Insights;
using Xunit;
using Xunit.Abstractions;

namespace Didyma.Core.Tests.Insights;

/// <summary>
/// Reads sessions, estimated plans and STATISTICS output from SQL Server LocalDB. Each test
/// creates and drops its own database (and login); returns early (and says so) when LocalDB is
/// not installed.
/// </summary>
public class InsightsLocalDbTests
{
    private const string Server = @"Server=(localdb)\MSSQLLocalDB;Integrated Security=true;TrustServerCertificate=true;Encrypt=false;";
    private const string Probe = "didyma_insights_probe";
    private readonly ITestOutputHelper _output;

    public InsightsLocalDbTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task A_runs_cost_comes_from_its_session_and_a_login_without_view_server_state_sees_only_its_own()
    {
        const string database = "DidymaTest Insights Session";
        using var admin = await OpenOrNullAsync();
        if (admin is null) return;
        await CreateAsync(admin, database);
        try
        {
            using var window = new SqlConnection(Server + $"Database={database};Pooling=false");
            await window.OpenAsync();

            var before = await SessionReading.ReadAsync(window, null, 5, CancellationToken.None);
            Assert.Equal(window.ServerProcessId, before!.SessionId);
            await ExecAsync(window, "SELECT COUNT(*) FROM dbo.FlightLeg WHERE Notes LIKE '%Q%';");
            var after = await SessionReading.ReadAsync(admin, window.ServerProcessId, 5, CancellationToken.None);
            var cost = RunCost.Between(before, after, TimeSpan.FromSeconds(1), null);
            _output.WriteLine(cost.Summary());
            Assert.True(cost.LogicalReads > 100, $"{cost.LogicalReads} reads");

            // As a login with no server permissions: its own session only, never the window's.
            await ExecAsync(admin, $"USE master; CREATE LOGIN [{Probe}] WITH PASSWORD = 'Probe-{Guid.NewGuid():N}!', CHECK_POLICY = OFF;");
            try
            {
                await ExecAsync(admin, $"EXECUTE AS LOGIN = '{Probe}';");
                try
                {
                    Assert.Null(await SessionReading.ReadAsync(admin, window.ServerProcessId, 5, CancellationToken.None));
                    Assert.Equal(admin.ServerProcessId, (await SessionReading.ReadAsync(admin, null, 5, CancellationToken.None))!.SessionId);
                }
                finally
                {
                    await ExecAsync(admin, "REVERT;");
                }
            }
            finally
            {
                await ExecAsync(admin, $"DROP LOGIN [{Probe}];");
            }

            // Under IMPLICIT_TRANSACTIONS a SELECT from a view would open a transaction in the window's session.
            await ExecAsync(window, "SET IMPLICIT_TRANSACTIONS ON;");
            Assert.True((await SessionReading.ReadAsync(window, null, 5, CancellationToken.None))!.IsPartial);
            using var count = new SqlCommand("SELECT @@TRANCOUNT;", window);
            Assert.Equal(0, (int)(await count.ExecuteScalarAsync())!);
        }
        finally
        {
            await DropAsync(admin, database);
        }
    }

    [Fact]
    public async Task An_estimated_plan_runs_nothing_and_its_create_index_is_valid()
    {
        const string database = "DidymaTest Insights Plan";
        using var admin = await OpenOrNullAsync();
        if (admin is null) return;
        await CreateAsync(admin, database);
        try
        {
            using var connection = new SqlConnection(Server + $"Database={database};Pooling=false");
            await connection.OpenAsync();
            var script = "DELETE FROM dbo.FlightLeg WHERE Destination = 'SIN';\r\nGO\r\nSELECT LegId FROM dbo.FlightLeg WHERE Destination = 'SIN' AND Origin = 'AMS';\r\n";

            var plans = await EstimatedPlan.ReadAsync(connection, EstimatedPlan.Batches(script), true, true, true, 30, CancellationToken.None);

            Assert.Equal(2, plans.Count);
            using (var rows = new SqlCommand("SELECT COUNT(*) FROM dbo.FlightLeg;", connection)) Assert.Equal(20000, (int)(await rows.ExecuteScalarAsync())!);
            var analysis = PlanAnalyzer.Analyze(plans);
            Assert.False(analysis.IsActual);
            var index = analysis.Findings.First(f => f.Kind == FindingKind.MissingIndex && f.Statement == 2);
            _output.WriteLine(index.Fix);
            await ExecAsync(admin, index.Fix!);
        }
        finally
        {
            await DropAsync(admin, database);
        }
    }

    [Fact]
    public async Task Statistics_io_and_time_messages_parse()
    {
        const string database = "DidymaTest Insights Messages";
        using var admin = await OpenOrNullAsync();
        if (admin is null) return;
        await CreateAsync(admin, database);
        try
        {
            using var window = new SqlConnection(Server + $"Database={database};Pooling=false");
            await window.OpenAsync();
            var messages = new StringBuilder();
            window.InfoMessage += (_, e) =>
            {
                foreach (SqlError error in e.Errors) messages.AppendLine(error.Message);
            };

            await ExecAsync(window, "SET STATISTICS IO, TIME ON; SELECT COUNT(*) FROM dbo.FlightLeg WHERE Origin = 'IST'; SET STATISTICS IO, TIME OFF;");

            var report = StatisticsReport.Parse(messages.ToString());
            Assert.True(report.Tables.Single(t => t.Table == "FlightLeg").LogicalReads > 100);
            Assert.NotEmpty(report.Statements);
        }
        finally
        {
            await DropAsync(admin, database);
        }
    }

    /// <summary>A made-up flight leg table of 20,000 rows, no index but its key.</summary>
    private static async Task CreateAsync(SqlConnection admin, string database)
    {
        await DropAsync(admin, database);
        await ExecAsync(admin, $@"CREATE DATABASE [{database}];");
        await ExecAsync(admin, $@"USE [{database}];
CREATE TABLE dbo.FlightLeg (LegId int IDENTITY PRIMARY KEY, Origin char(3) NOT NULL, Destination char(3) NOT NULL, Notes varchar(200) NOT NULL);
WITH n AS (SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_objects a CROSS JOIN sys.all_objects b)
INSERT dbo.FlightLeg (Origin, Destination, Notes)
SELECT CHOOSE(i % 4 + 1, 'IST', 'AMS', 'FRA', 'CDG'), CHOOSE(i % 3 + 1, 'SIN', 'JFK', 'NRT'), REPLICATE(CHAR(65 + i % 26), 120) FROM n;
-- An index the queries cannot use: without any, SQL Server takes a trivial plan and suggests no index.
CREATE INDEX IX_FlightLeg_Notes ON dbo.FlightLeg (Notes);
USE master;");
    }

    private static Task DropAsync(SqlConnection admin, string database) =>
        ExecAsync(admin, $"USE master; IF DB_ID(N'{database}') IS NOT NULL BEGIN ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]; END;");

    private async Task<SqlConnection?> OpenOrNullAsync()
    {
        var connection = new SqlConnection(Server);
        try
        {
            await connection.OpenAsync();
            return connection;
        }
        catch (Exception ex)
        {
            _output.WriteLine($"LocalDB not available, test not run: {ex.Message}");
            connection.Dispose();
            return null;
        }
    }

    private static async Task ExecAsync(SqlConnection connection, string sql)
    {
        using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
        await command.ExecuteNonQueryAsync();
    }
}
