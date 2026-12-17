using System;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Didyma.Core.Results;
using Xunit;
using Xunit.Abstractions;

namespace Didyma.Core.Tests.Results;

/// <summary>
/// Sends grid rows to a #temp table on SQL Server LocalDB as Send to #temp Table does (the CREATE
/// text, then SqlBulkCopy from a <see cref="GridDataReader"/>) and reads them back on the same
/// connection. Needs no database of its own; returns early (and says so) when LocalDB is not installed.
/// </summary>
public class TempTableLocalDbTests
{
    private const string Server = @"Server=(localdb)\MSSQLLocalDB;Integrated Security=true;TrustServerCertificate=true;Encrypt=false;";
    private readonly ITestOutputHelper _output;

    public TempTableLocalDbTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task Grid_text_lands_typed_in_a_temp_table_of_the_same_session()
    {
        using var connection = await OpenOrNullAsync();
        if (connection is null) return;

        // The grid shows CLR types as their bytes.
        var location = "0x" + Convert.ToHexString((byte[])(await ScalarAsync(connection, "SELECT CAST(geography::Point(47.65, -122.34, 4326) AS varbinary(max));"))!);
        var node = "0x" + Convert.ToHexString((byte[])(await ScalarAsync(connection, "SELECT CAST(hierarchyid::Parse('/1/2/') AS varbinary(max));"))!);
        var header = new ResultTable(
            new[] { "Id", "Price", "Big", "At", "Notes", "Payload", "Active", "Ref", "Location", "Node" },
            new[] { "int", "decimal(18,2)", "decimal(38,10)", "datetime2(7)", "nvarchar(max)", "varbinary(max)", "bit", "uniqueidentifier", "geography", "hierarchyid" },
            Array.Empty<string?[]>());
        var notes = new string('x', 10_000) + "\u00fc";
        var rows = new[]
        {
            new string?[] { "1", "10.50", "12345678901234567890123456.1234567890", "2024-01-31 13:45:10.1234567", notes, "0x0A1BFF", "1", "6F9619FF-8B86-D011-B42D-00C04FC964FF", location, node },
            new string?[] { "2", null, null, null, null, null, null, null, null, null },
        };
        var name = ResultFormatter.TempTableName("Order Lines")!;

        // Twice: the second send replaces the table the first one made.
        for (var send = 0; send < 2; send++)
        {
            using (var create = new SqlCommand(ResultFormatter.CreateTempTable(header, name), connection)) create.ExecuteNonQuery();
            using var reader = new GridDataReader(rows, header.Types);
            using var bulk = new SqlBulkCopy(connection) { DestinationTableName = name };
            bulk.WriteToServer(reader);
            Assert.Equal(2, reader.RowsRead);
        }

        using var command = new SqlCommand($"SELECT Id, Price, CONVERT(varchar(50), Big), At, Notes, Payload, Active, Ref, Location.STAsText(), Node.ToString() FROM {name} ORDER BY Id;", connection);
        using var read = await command.ExecuteReaderAsync();
        Assert.True(await read.ReadAsync());
        Assert.Equal(1, read.GetInt32(0));
        Assert.Equal(10.50m, read.GetDecimal(1));
        Assert.Equal("12345678901234567890123456.1234567890", read.GetString(2));
        Assert.Equal(new DateTime(2024, 1, 31, 13, 45, 10).AddTicks(1234567), read.GetDateTime(3));
        Assert.Equal(notes, read.GetString(4));
        Assert.Equal(new byte[] { 0x0A, 0x1B, 0xFF }, (byte[])read[5]);
        Assert.True(read.GetBoolean(6));
        Assert.Equal(Guid.Parse("6F9619FF-8B86-D011-B42D-00C04FC964FF"), read.GetGuid(7));
        Assert.Equal("POINT (-122.34 47.65)", read.GetString(8));
        Assert.Equal("/1/2/", read.GetString(9));
        Assert.True(await read.ReadAsync());
        for (var c = 1; c < read.FieldCount; c++) Assert.True(read.IsDBNull(c));
        Assert.False(await read.ReadAsync());
    }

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

    private static async Task<object?> ScalarAsync(SqlConnection connection, string sql)
    {
        using var command = new SqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }
}
