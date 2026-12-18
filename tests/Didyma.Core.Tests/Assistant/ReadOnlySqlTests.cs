using Didyma.Core.Assistant;
using Xunit;

namespace Didyma.Core.Tests.Assistant;

public class ReadOnlySqlTests
{
    [Theory]
    [InlineData("SELECT * FROM ops.FlightLeg AS FL WHERE FL.Origin = 'IST'")]
    [InlineData("WITH L AS (SELECT FlightLegId FROM ops.FlightLeg) SELECT * FROM L")]
    [InlineData("SELECT 1; SELECT 2;")]
    [InlineData("-- DELETE FROM ops.FlightLeg\nSELECT 1")]
    [InlineData("SELECT 'DROP TABLE x' AS Note")]
    [InlineData("SELECT * FROM AeroOpsArchive.ops.FlightLeg FL WITH (NOLOCK)")]
    [InlineData("SELECT * FROM [delete]")]
    [InlineData("SELECT 1\nGO\nSELECT 2")]
    [InlineData("SELECT 1\r\n  go 1  \r\nSELECT 2")]
    [InlineData("SELECT ':x' AS A")]
    [InlineData("SELECT 1 -- :r")]
    [InlineData("SELECT Origin FROM ops.FlightLeg ORDER BY Origin OFFSET 0 ROWS FETCH NEXT 10 ROWS ONLY")]
    public void Read_only(string sql) => Assert.True(ReadOnlySql.IsReadOnly(sql));

    [Theory]
    [InlineData("SELECT * INTO #L FROM ops.FlightLeg")]
    [InlineData("DELETE FROM ops.FlightLeg")]
    [InlineData("SELECT 1; UPDATE ops.FlightLeg SET Gate = 'A1'")]
    [InlineData("EXEC sp_who2")]
    [InlineData("SELECT * FROM OPENROWSET('SQLNCLI', 'x', 'SELECT 1')")]
    [InlineData("SET NOCOUNT ON; SELECT 1")]
    [InlineData("WITH L AS (SELECT 1 AS A) DELETE FROM ops.FlightLeg")]
    [InlineData("DECLARE @x int = 1; SELECT @x")]
    [InlineData("BEGIN TRAN; SELECT 1")]
    [InlineData("")]
    [InlineData("WAITFOR DELAY '00:01'")]
    [InlineData("SELECT 1\nGO\nDELETE FROM ops.FlightLeg")]
    [InlineData("SELECT dbo.sp_helper()")]
    [InlineData("SELECT 'x\nGO\nSELECT 1--' ; DELETE FROM ops.FlightLeg")]
    [InlineData("/* x\nGO\ny */ SELECT 1 ; DELETE FROM ops.FlightLeg")]
    [InlineData("SELECT 'unclosed")]
    [InlineData("SELECT 1\n:!! dir C:\\")]
    [InlineData("SELECT 1\n!! dir")]
    [InlineData("SELECT 1\n:r C:\\temp\\x.sql")]
    [InlineData("SELECT 1\n:connect other")]
    [InlineData("SELECT 1\n:setvar t \"x\"")]
    [InlineData("SELECT $(x)")]
    [InlineData("SELECT 'a\n  :r x.sql\nb' AS A")]
    [InlineData("SELECT 'x\nGO\nDELETE FROM ops.FlightLeg\nGO\nSELECT ''y'")]
    [InlineData("SELECT 1 /*\nGO\nDELETE FROM ops.FlightLeg\nGO\n*/")]
    [InlineData("SELECT 1 /* /* */\nGO\nDELETE FROM ops.FlightLeg\nGO\n*/ */")]
    [InlineData("SELECT 1\nGO 1000000")]
    [InlineData("SELECT 1\nGO 5\nSELECT 2")]
    [InlineData("SELECT NEXT VALUE FOR ops.LegNumber")]
    [InlineData("SELECT FlightLegId, NEXT VALUE FOR ops.LegNumber AS N FROM ops.FlightLeg")]
    public void Not_read_only(string sql) => Assert.False(ReadOnlySql.IsReadOnly(sql));
}
