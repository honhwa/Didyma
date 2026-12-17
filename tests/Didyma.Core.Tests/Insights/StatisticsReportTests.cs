using System.Linq;
using Didyma.Core.Insights;
using Xunit;

namespace Didyma.Core.Tests.Insights;

public class StatisticsReportTests
{
    [Fact]
    public void Reads_the_messages_of_a_real_run_per_table_and_per_statement()
    {
        // SET STATISTICS IO, TIME ON output captured from SQL Server 2025 LocalDB, with a DBCC line before it.
        var report = StatisticsReport.Parse(PlanAnalyzerTests.Sample("statistics-io-time.txt"));

        Assert.Equal(new[] { "CargoManifest", "GateEvent", "MaintenanceLog", "Workfile", "Worktable" }, report.Tables.Select(t => t.Table));
        Assert.Equal(new TableIo("CargoManifest", 2, 10400, 7, 10001, 0, 0), report.Tables[0]);
        Assert.Equal(new TableIo("MaintenanceLog", 1, 5, 1, 3, 300, 300), report.Tables[2]);
        Assert.Equal(new TableIo("Total", 4, 11770, 11, 11365, 300, 300), report.Total);
        Assert.Equal(0.862, report.Share(report.Tables[0]), 3);

        Assert.Equal(new[] { new StatementTime(1, 94, 111, 11370), new StatementTime(2, 0, 1, 395), new StatementTime(3, 0, 59, 305) }, report.Statements);
        Assert.Equal((15L, 19L), (report.CompileCpuMs, report.CompileElapsedMs));
    }

    [Fact]
    public void Reads_the_older_format_temp_tables_and_what_ssms_adds_around_it()
    {
        const string messages = @"SQL Server parse and compile time:
   CPU time = 0 ms, elapsed time = 3 ms.

(1204 rows affected)
Table '#Legs_______________________________________________________________________________________________________________000000000012'. Scan count 1, logical reads 30, physical reads 0, read-ahead reads 0, lob logical reads 0, lob physical reads 0, lob read-ahead reads 0.
Table 'Leg''s Archive'. Scan count 3, logical reads 70, physical reads 2, read-ahead reads 66, lob logical reads 0, lob physical reads 0, lob read-ahead reads 0.
Tabla 'Vuelo'. Recuento de exámenes 1, lecturas lógicas 9.

 SQL Server Execution Times:
   CPU time = 16 ms,  elapsed time = 120 ms.

Completion time: 2026-12-17T21:14:03.5512345+03:00
";
        var report = StatisticsReport.Parse(messages);

        Assert.Equal(new[] { new TableIo("Leg's Archive", 3, 70, 2, 66, 0, 0), new TableIo("#Legs", 1, 30, 0, 0, 0, 0) }, report.Tables);
        Assert.Equal(new StatementTime(1, 16, 120, 100), Assert.Single(report.Statements));
    }

    [Fact]
    public void Text_without_statistics_is_empty() => Assert.True(StatisticsReport.Parse("(3 rows affected)\r\nCommands completed successfully.").IsEmpty);
}
