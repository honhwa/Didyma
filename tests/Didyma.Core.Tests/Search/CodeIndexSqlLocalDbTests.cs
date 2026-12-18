using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Didyma.Core.Search;
using Microsoft.Data.SqlClient;
using Xunit;
using Xunit.Abstractions;

namespace Didyma.Core.Tests.Search;

/// <summary>
/// Runs <see cref="CodeIndexSql.Modules"/>, <see cref="CodeIndexSql.ModifyDates"/> and
/// <see cref="CodeIndexSql.ModulesById"/> against SQL Server LocalDB. Creates and drops its own
/// database; returns early (and says so) when LocalDB is not installed.
/// </summary>
public class CodeIndexSqlLocalDbTests
{
    private const string Server = @"Server=(localdb)\MSSQLLocalDB;Integrated Security=true;TrustServerCertificate=true;Encrypt=false;";
    private readonly ITestOutputHelper _output;

    public CodeIndexSqlLocalDbTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task Modules_and_modify_dates_agree_and_modules_by_id_filters_including_a_computed_column()
    {
        const string database = "DidymaTest SqlSearch CodeIndex";
        using var admin = await OpenOrNullAsync();
        if (admin is null) return;
        await CreateAsync(admin, database);
        try
        {
            using var window = new SqlConnection(Server + $"Database={database};Pooling=false");
            await window.OpenAsync();

            var modules = await ReadModulesAsync(window, CodeIndexSql.Modules);
            var modifyDateIds = await ReadIdsAsync(window, CodeIndexSql.ModifyDates);

            Assert.Equal(modules.Select(r => r.ObjectId).OrderBy(id => id), modifyDateIds.OrderBy(id => id));

            // One row per kind created, confirming every UNION ALL branch contributes, and in
            // particular that the object-scoped (DML) trigger has a real schema_id (so branch 1's
            // JOIN sys.schemas picks it up) while the database-scoped (DDL) one does not (so it
            // needs its own branch, with schema '').
            Assert.Equal("OpenFlightLegs", modules.Single(r => r.Kind == (byte)CodeKind.View).Name);
            Assert.Equal("GetFlightLegs", modules.Single(r => r.Kind == (byte)CodeKind.Procedure).Name);
            var objectTrigger = modules.Single(r => r.Kind == (byte)CodeKind.Trigger && r.Name == "TR_FlightLeg_Audit");
            Assert.Equal("ops", objectTrigger.Schema);
            var ddlTrigger = modules.Single(r => r.Kind == (byte)CodeKind.Trigger && r.Name == "DDL_LogAlterTable");
            Assert.Equal("", ddlTrigger.Schema);
            Assert.Equal("CK_FlightLeg_Destination", modules.Single(r => r.Kind == (byte)CodeKind.CheckConstraint).Name);
            Assert.Equal("DF_FlightLeg_Status", modules.Single(r => r.Kind == (byte)CodeKind.DefaultConstraint).Name);
            var computedColumn = modules.Single(r => r.Kind == (byte)CodeKind.ComputedColumn);
            Assert.Equal("DurationMinutes", computedColumn.Name);
            Assert.Contains(computedColumn.ObjectId, modifyDateIds);

            var requested = new[] { computedColumn.ObjectId, modules[0].ObjectId };
            var filtered = await ReadIdsAsync(window, CodeIndexSql.ModulesById(requested));
            Assert.Equal(requested.OrderBy(id => id), filtered.OrderBy(id => id));
        }
        finally
        {
            await DropAsync(admin, database);
        }
    }

    /// <summary>One of each kind Modules/ModifyDates reads: a table with a computed column, a view, a procedure, an object- and a database-scoped trigger, a check and a default constraint.</summary>
    private static async Task CreateAsync(SqlConnection admin, string database)
    {
        await DropAsync(admin, database);
        await ExecAsync(admin, $"CREATE DATABASE [{database}];");
        using var window = new SqlConnection(Server + $"Database={database};Pooling=false");
        await window.OpenAsync();
        await ExecAsync(window, "CREATE SCHEMA ops;");
        await ExecAsync(window, @"CREATE TABLE ops.FlightLeg (
    LegId int IDENTITY PRIMARY KEY,
    Origin char(3) NOT NULL,
    Destination char(3) NOT NULL,
    Status varchar(20) NOT NULL CONSTRAINT DF_FlightLeg_Status DEFAULT ('Scheduled'),
    DepartureUtc datetime2 NOT NULL,
    ArrivalUtc datetime2 NOT NULL,
    DurationMinutes AS DATEDIFF(MINUTE, DepartureUtc, ArrivalUtc),
    CONSTRAINT CK_FlightLeg_Destination CHECK (Destination <> Origin)
);");
        await ExecAsync(window, "CREATE VIEW ops.OpenFlightLegs AS SELECT LegId, Origin, Destination FROM ops.FlightLeg WHERE Status = 'Scheduled';");
        await ExecAsync(window, "CREATE PROCEDURE ops.GetFlightLegs AS SELECT * FROM ops.FlightLeg;");
        await ExecAsync(window, "CREATE TRIGGER ops.TR_FlightLeg_Audit ON ops.FlightLeg AFTER INSERT AS BEGIN SET NOCOUNT ON; END;");
        await ExecAsync(window, "CREATE TRIGGER DDL_LogAlterTable ON DATABASE FOR ALTER_TABLE AS BEGIN SET NOCOUNT ON; END;");
    }

    private static Task DropAsync(SqlConnection admin, string database) =>
        ExecAsync(admin, $"IF DB_ID(N'{database}') IS NOT NULL BEGIN ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]; END;");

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

    private static async Task<List<long>> ReadIdsAsync(SqlConnection connection, string sql)
    {
        var ids = new List<long>();
        using var command = new SqlCommand(sql, connection) { CommandTimeout = 60 };
        using var reader = await command.ExecuteReaderAsync();
        do
        {
            while (await reader.ReadAsync())
            {
                ids.Add(reader.GetInt64(reader.GetOrdinal("object_id")));
            }
        } while (await reader.NextResultAsync());

        return ids;
    }

    private static async Task<List<(long ObjectId, byte Kind, string Schema, string Name)>> ReadModulesAsync(SqlConnection connection, string sql)
    {
        var rows = new List<(long, byte, string, string)>();
        using var command = new SqlCommand(sql, connection) { CommandTimeout = 60 };
        using var reader = await command.ExecuteReaderAsync();
        do
        {
            while (await reader.ReadAsync())
            {
                rows.Add((reader.GetInt64(reader.GetOrdinal("object_id")), reader.GetByte(reader.GetOrdinal("kind")),
                    reader.GetString(reader.GetOrdinal("schema")), reader.GetString(reader.GetOrdinal("name"))));
            }
        } while (await reader.NextResultAsync());

        return rows;
    }
}
