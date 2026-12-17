using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Didyma.Core.Catalog;
using Xunit;
using Xunit.Abstractions;

namespace Didyma.Core.Tests.Catalog;

public class SqlTypeFormatterTests
{
    [Theory]
    [InlineData("nvarchar", 300, 0, 0, "NVARCHAR(150)")]
    [InlineData("varchar", -1, 0, 0, "VARCHAR(MAX)")]
    [InlineData("nvarchar", -1, 0, 0, "NVARCHAR(MAX)")]
    [InlineData("decimal", 9, 18, 2, "DECIMAL(18,2)")]
    [InlineData("datetime2", 8, 27, 7, "DATETIME2(7)")]
    [InlineData("int", 4, 10, 0, "INT")]
    [InlineData("bit", 1, 1, 0, "BIT")]
    public void Formats(string type, short maxLength, byte precision, byte scale, string expected) =>
        Assert.Equal(expected, SqlTypeFormatter.Format(type, maxLength, precision, scale));
}

/// <summary>
/// Runs the real catalog queries against SQL Server LocalDB. Creates and drops its own
/// database; returns early (and says so) when LocalDB is not installed.
/// </summary>
public class CatalogLoaderLocalDbTests
{
    private const string Server = @"Server=(localdb)\MSSQLLocalDB;Integrated Security=true;TrustServerCertificate=true;Encrypt=false;";
    private const string Database = "DidymaTest Catalog"; // the space proves three-part names are quoted
    private readonly ITestOutputHelper _output;

    public CatalogLoaderLocalDbTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task Loads_objects_columns_keys_and_foreign_keys()
    {
        using var connection = await OpenOrNullAsync();
        if (connection is null) return;

        await ExecAsync(connection, $"IF DB_ID(N'{Database}') IS NOT NULL BEGIN ALTER DATABASE [{Database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{Database}]; END; CREATE DATABASE [{Database}];");
        try
        {
            await ExecAsync(connection, $@"USE [{Database}];
EXEC('CREATE SCHEMA sales');
CREATE TABLE dbo.Product (ProductId INT IDENTITY PRIMARY KEY, Name NVARCHAR(150) NOT NULL, Price DECIMAL(18,2) NULL, PriceWithTax AS Price * 1.2, Version ROWVERSION);
CREATE TABLE dbo.ProductVariant (ProductVariantId INT PRIMARY KEY, ProductId INT NOT NULL REFERENCES dbo.Product(ProductId), Barcode VARCHAR(50));
CREATE TABLE sales.[Order Line] (OrderId INT NOT NULL, LineNumber INT NOT NULL, ProductId INT, Notes VARCHAR(MAX), CONSTRAINT PK_OL PRIMARY KEY (OrderId, LineNumber));
EXEC('CREATE VIEW dbo.vProduct AS SELECT ProductId, Name FROM dbo.Product');
EXEC('CREATE PROCEDURE dbo.GetProduct @ProductId INT, @Name NVARCHAR(150) = NULL, @Found BIT OUTPUT AS SELECT 1');
EXEC('CREATE FUNCTION dbo.PriceOf (@ProductId INT) RETURNS DECIMAL(18,2) AS BEGIN RETURN 0 END');");

            var names = await CatalogLoader.LoadDatabaseNamesAsync(connection, CancellationToken.None);
            Assert.Contains(Database, names);

            var catalog = await CatalogLoader.LoadDatabaseAsync(connection, Database, CancellationToken.None);

            var product = catalog.Find(null, "product")!;
            Assert.Equal(ObjectKind.Table, product.Kind);
            Assert.Equal(new[] { "ProductId", "Name", "Price", "PriceWithTax", "Version" }, product.Columns.Select(c => c.Name));
            Assert.Equal(new[] { true, true, true, false, false }, product.Columns.Select(c => c.Insertable));
            Assert.Equal(new ColumnInfo("ProductId", "INT", false, true, true), product.Columns[0]);
            Assert.Equal(new ColumnInfo("Name", "NVARCHAR(150)", false, false, false), product.Columns[1]);
            Assert.Equal("DECIMAL(18,2)", product.Columns[2].Type);

            var orderLine = catalog.Find("sales", "Order Line")!;
            Assert.Equal(new[] { true, true, false, false }, orderLine.Columns.Select(c => c.PrimaryKey));
            Assert.Equal("VARCHAR(MAX)", orderLine.Columns[3].Type);

            Assert.Equal(0L, product.RowCount);
            Assert.Equal(ObjectKind.View, catalog.Find("dbo", "vProduct")!.Kind);
            Assert.Null(catalog.Find("dbo", "vProduct")!.RowCount);
            var procedure = catalog.Find(null, "GetProduct")!;
            Assert.Equal(ObjectKind.Procedure, procedure.Kind);
            Assert.Equal(new[] { new ParameterInfo("@ProductId", "INT", false), new ParameterInfo("@Name", "NVARCHAR(150)", false), new ParameterInfo("@Found", "BIT", true) },
                procedure.Parameters);
            Assert.Equal(new[] { new ParameterInfo("@ProductId", "INT", false) }, catalog.Find(null, "PriceOf")!.Parameters);
            Assert.Null(product.Parameters);

            var fk = Assert.Single(catalog.ForeignKeys);
            Assert.Equal(("dbo", "ProductVariant", "dbo", "Product"), (fk.FromSchema, fk.FromTable, fk.ToSchema, fk.ToTable));
            Assert.Equal(new KeyColumnPair("ProductId", "ProductId"), Assert.Single(fk.Columns));
        }
        finally
        {
            await ExecAsync(connection, $"USE master; ALTER DATABASE [{Database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{Database}];");
        }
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

    private static async Task ExecAsync(SqlConnection connection, string sql)
    {
        using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
        await command.ExecuteNonQueryAsync();
    }
}
