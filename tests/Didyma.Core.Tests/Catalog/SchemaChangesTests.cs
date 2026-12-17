using System.Linq;
using Didyma.Core.Catalog;
using Xunit;

namespace Didyma.Core.Tests.Catalog;

public class SchemaChangesTests
{
    [Theory]
    [InlineData("CREATE TABLE dbo.Orders (Id INT);", "Shop")]
    [InlineData("CREATE OR ALTER VIEW dbo.Recent AS SELECT 1 AS X;", "Shop")]
    [InlineData("DROP PROCEDURE IF EXISTS dbo.Refresh;", "Shop")]
    [InlineData("SELECT * INTO dbo.OrdersCopy FROM dbo.Orders;", "Shop")]
    [InlineData("EXEC sp_rename 'dbo.Orders.Total', 'Amount', 'COLUMN';", "Shop")]
    [InlineData("USE [Sales];\nGO\nALTER TABLE dbo.Lines ADD Note NVARCHAR(100);", "Sales")]
    [InlineData("CREATE DATABASE Archive;", "")]
    [InlineData("CREATE TABLE dbo.A (Id INT);\nUSE Sales;\nDROP VIEW dbo.B;", "Shop,Sales")]
    public void Changes_are_found_in_the_database_they_run_in(string script, string expected) =>
        Assert.Equal(expected.Split(','), SchemaChanges.Of(script, "Shop").ToArray());

    [Theory]
    [InlineData("SELECT * FROM dbo.Orders;")]
    [InlineData("CREATE TABLE #Work (Id INT); DROP TABLE IF EXISTS #Work;")]
    [InlineData("SELECT Id INTO #Copy FROM dbo.Orders; INSERT INTO dbo.Orders (Id) VALUES (1);")]
    [InlineData("DECLARE @t TABLE (Id INT); FETCH NEXT FROM c INTO @Id; MERGE INTO dbo.T AS T USING dbo.S AS S ON 1 = 0 WHEN NOT MATCHED THEN INSERT (Id) VALUES (S.Id);")]
    [InlineData("-- CREATE TABLE dbo.Commented (Id INT)\nSELECT 'DROP VIEW dbo.Quoted';")]
    [InlineData("CREATE INDEX IX_Orders_Date ON dbo.Orders (OrderDate); ALTER DATABASE Shop SET RECOVERY SIMPLE;")]
    public void Nothing_else_makes_a_catalog_stale(string script) =>
        Assert.Empty(SchemaChanges.Of(script, "Shop"));
}
