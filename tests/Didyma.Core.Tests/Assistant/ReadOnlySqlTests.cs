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
    [InlineData("SELECT 1\nGO 5\nSELECT 2")]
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
    public void Not_read_only(string sql) => Assert.False(ReadOnlySql.IsReadOnly(sql));
}
