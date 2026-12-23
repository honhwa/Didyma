using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Didyma.Core.Search;
using Microsoft.Data.SqlClient;
using Xunit;
using Xunit.Abstractions;

namespace Didyma.Core.Tests.Search;

/// <summary>
/// Runs <see cref="CodeIndexLoader.RefreshAsync"/> end to end against SQL Server LocalDB: a first
/// full read, then an incremental one after an ALTER, a DROP and a CREATE, then one that finds
/// nothing to do. Creates and drops its own database; returns early (and says so) when LocalDB is
/// not installed.
/// </summary>
public class CodeIndexLoaderLocalDbTests
{
    private const string Server = @"Server=(localdb)\MSSQLLocalDB;Integrated Security=true;TrustServerCertificate=true;Encrypt=false;";
    private readonly ITestOutputHelper _output;

    public CodeIndexLoaderLocalDbTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task A_refresh_reads_everything_once_then_only_what_changed()
    {
        const string database = "DidymaTest SqlSearch Refresh";
        using var admin = await OpenOrNullAsync();
        if (admin is null) return;
        await ExecAsync(admin, Drop(database));
        await ExecAsync(admin, $"CREATE DATABASE [{database}];");
        try
        {
            using var window = new SqlConnection(Server + $"Database={database};Pooling=false");
            await window.OpenAsync();
            await ExecAsync(window, "CREATE SCHEMA ops;");
            await ExecAsync(window, "CREATE TABLE ops.FlightLeg (LegId int PRIMARY KEY, Origin char(3) NOT NULL, Destination char(3) NOT NULL, CONSTRAINT CK_FlightLeg_Destination CHECK (Destination <> Origin));");
            await ExecAsync(window, "CREATE VIEW ops.OpenFlightLegs AS SELECT LegId FROM ops.FlightLeg;");
            await ExecAsync(window, "CREATE PROCEDURE ops.GetFlightLegs AS SELECT LegId FROM ops.FlightLeg;");

            var progress = new List<int>();
            var first = await CodeIndexLoader.RefreshAsync(window, database, null, progress.Add, CancellationToken.None);

            Assert.Equal(database, first.Database);
            Assert.Equal(new[] { "CK_FlightLeg_Destination", "GetFlightLegs", "OpenFlightLegs" }, first.Objects.Select(o => o.Name).OrderBy(n => n));
            Assert.All(first.Objects, o => Assert.Equal(database, o.Database));
            Assert.Equal(0, progress.First());
            var check = first.Objects.Single(o => o.Kind == CodeKind.CheckConstraint);

            // datetime modify_date has a resolution of about 3 ms; make sure the ALTER lands later.
            await ExecAsync(window, "WAITFOR DELAY '00:00:00.050';");
            await ExecAsync(window, "ALTER PROCEDURE ops.GetFlightLegs AS SELECT LegId, Origin FROM ops.FlightLeg;");
            await ExecAsync(window, "DROP VIEW ops.OpenFlightLegs;");
            await ExecAsync(window, "CREATE PROCEDURE ops.GetOpenFlightLegs AS SELECT LegId FROM ops.FlightLeg WHERE Origin = 'IST';");

            progress.Clear();
            var second = await CodeIndexLoader.RefreshAsync(window, database, first, progress.Add, CancellationToken.None);

            Assert.Equal(new[] { "CK_FlightLeg_Destination", "GetFlightLegs", "GetOpenFlightLegs" }, second.Objects.Select(o => o.Name).OrderBy(n => n));
            Assert.Contains("Origin FROM", second.Objects.Single(o => o.Name == "GetFlightLegs").Definition);
            Assert.Same(check, second.Objects.Single(o => o.Kind == CodeKind.CheckConstraint));
            Assert.NotEmpty(progress);

            progress.Clear();
            var third = await CodeIndexLoader.RefreshAsync(window, database, second, progress.Add, CancellationToken.None);

            Assert.Same(second, third);
            Assert.Empty(progress);

            // msdb's job tables exist even where SQL Agent does not run (LocalDB); the read must work there.
            var jobs = await CodeIndexLoader.RefreshJobsAsync(admin, null, CancellationToken.None);
            Assert.Equal("", jobs.Database);
            Assert.All(jobs.Objects, j => Assert.Equal(CodeKind.JobStep, j.Kind));
            Assert.Same(jobs, await CodeIndexLoader.RefreshJobsAsync(admin, jobs, CancellationToken.None));
        }
        finally
        {
            await ExecAsync(admin, Drop(database));
        }
    }

    private static string Drop(string database) =>
        $"IF DB_ID(N'{database}') IS NOT NULL BEGIN ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]; END;";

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
        using var command = new SqlCommand(sql, connection) { CommandTimeout = 60 };
        await command.ExecuteNonQueryAsync();
    }
}
