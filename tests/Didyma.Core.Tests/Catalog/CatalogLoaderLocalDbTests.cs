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

    [Fact]
    public async Task Loads_descriptions_owners_classifications_and_indexes()
    {
        const string db = "DidymaTest Owner's Catalog"; // the quote proves the classification query's literals are escaped
        using var connection = await OpenOrNullAsync();
        if (connection is null) return;

        var drop = $"IF DB_ID(N'{db.Replace("'", "''")}') IS NOT NULL BEGIN ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}]; END;";
        await ExecAsync(connection, drop + $" CREATE DATABASE [{db}];");
        try
        {
            await ExecAsync(connection, $@"USE [{db}];
CREATE USER Auditor WITHOUT LOGIN;
EXEC('CREATE SCHEMA crm AUTHORIZATION Auditor');
CREATE TABLE crm.Leads (LeadId INT PRIMARY KEY);
CREATE TABLE dbo.Customers (CustomerId INT IDENTITY CONSTRAINT PK_Customers PRIMARY KEY, Email NVARCHAR(200) NULL, Phone VARCHAR(30) NULL, Region INT NOT NULL, Notes NVARCHAR(MAX) NULL);
CREATE INDEX IX_Customers_Region ON dbo.Customers (Region DESC, CustomerId) INCLUDE (Email, Phone);
CREATE UNIQUE INDEX UX_Customers_Email ON dbo.Customers (Email) WHERE Email IS NOT NULL;
EXEC sys.sp_addextendedproperty N'MS_Description', N'  People who buy from the shop. ', N'SCHEMA', N'dbo', N'TABLE', N'Customers';
EXEC sys.sp_addextendedproperty N'MS_Description', N'Where invoices go.', N'SCHEMA', N'dbo', N'TABLE', N'Customers', N'COLUMN', N'Email';
DECLARE @long NVARCHAR(1000) = REPLICATE(N'word ', 150);
EXEC sys.sp_addextendedproperty N'MS_Description', @long, N'SCHEMA', N'dbo', N'TABLE', N'Customers', N'COLUMN', N'Notes';
ADD SENSITIVITY CLASSIFICATION TO dbo.Customers.Email WITH (LABEL = 'Confidential', INFORMATION_TYPE = 'Contact Info', RANK = HIGH);
EXEC('CREATE PROCEDURE dbo.FindCustomer @Email NVARCHAR(200) AS SELECT 1');
EXEC sys.sp_addextendedproperty N'MS_Description', N'Find a customer by email.', N'SCHEMA', N'dbo', N'PROCEDURE', N'FindCustomer';
EXEC sys.sp_addextendedproperty N'MS_Description', N'Matched exactly.', N'SCHEMA', N'dbo', N'PROCEDURE', N'FindCustomer', N'PARAMETER', N'@Email';");

            var catalog = await CatalogLoader.LoadDatabaseAsync(connection, db, CancellationToken.None);

            var customers = catalog.Find("dbo", "Customers")!;
            Assert.Equal("People who buy from the shop.", customers.Description);
            Assert.Equal("dbo", customers.Owner);
            Assert.Equal("Auditor", catalog.Find("crm", "Leads")!.Owner);
            var email = customers.Columns.Single(c => c.Name == "Email");
            Assert.Equal("Where invoices go.", email.Description);
            Assert.Equal(new Classification("Confidential", "Contact Info", 30), email.Classification);
            Assert.Null(customers.Columns.Single(c => c.Name == "Phone").Classification);
            var notes = customers.Columns.Single(c => c.Name == "Notes").Description!;
            Assert.True(notes.Length <= CatalogText.MaxDescription && notes.EndsWith("…", StringComparison.Ordinal), notes);

            var procedure = catalog.Find("dbo", "FindCustomer")!;
            Assert.Equal("Find a customer by email.", procedure.Description);
            Assert.Equal(new ParameterInfo("@Email", "NVARCHAR(200)", false, "Matched exactly."), Assert.Single(procedure.Parameters!));

            var indexes = await CatalogLoader.LoadIndexesAsync(connection, db, "dbo", "Customers", CancellationToken.None);
            Assert.Equal(new[] { "PK_Customers", "IX_Customers_Region", "UX_Customers_Email" }, indexes.Select(i => i.Name));
            Assert.Equal("CLUSTERED PRIMARY KEY (CustomerId)", indexes[0].Definition);
            Assert.Equal("NONCLUSTERED (Region DESC, CustomerId) INCLUDE (Email, Phone)", indexes[1].Definition);
            Assert.Equal("UNIQUE NONCLUSTERED (Email) WHERE ([Email] IS NOT NULL)", indexes[2].Definition);
            Assert.Empty(await CatalogLoader.LoadIndexesAsync(connection, db, "dbo", "NoSuchTable", CancellationToken.None));
        }
        finally
        {
            await ExecAsync(connection, "USE master; " + drop);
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
