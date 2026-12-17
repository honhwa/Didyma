using Didyma.Core.Refactoring;
using Xunit;

namespace Didyma.Core.Tests.Refactoring;

public class ExecuteSqlTests
{
    private static string? Unwrapped(string text) =>
        ExecuteSql.Unwrap(text) is { } edit ? text.Remove(edit.Start, edit.Length).Insert(edit.Start, edit.NewText) : null;

    [Fact]
    public void Named_values_become_declares_with_values()
    {
        const string captured = "exec sp_executesql N'SELECT * FROM dbo.Orders WHERE CustomerId = @p0 AND Note = N''it''''s''',N'@p0 int,@p1 nvarchar(50)',@p0=42,@p1=N'x'";
        Assert.Equal("DECLARE @p0 INT = 42;\nDECLARE @p1 NVARCHAR(50) = N'x';\n\nSELECT * FROM dbo.Orders WHERE CustomerId = @p0 AND Note = N'it''s'", Unwrapped(captured));
    }

    [Fact]
    public void Positional_values_and_output_parameters()
    {
        const string captured = "EXEC sys.sp_executesql N'SELECT @total = SUM(Total) FROM dbo.Orders WHERE Id > @min;', N'@min INT, @total DECIMAL(18, 2) OUTPUT', 10, @result OUTPUT;";
        Assert.Equal("DECLARE @min INT = 10;\nDECLARE @total DECIMAL(18, 2);\n\nSELECT @total = SUM(Total) FROM dbo.Orders WHERE Id > @min;", Unwrapped(captured));
    }

    [Fact]
    public void A_call_without_parameters_is_just_the_statement() =>
        Assert.Equal("SELECT 1", Unwrapped("EXECUTE sp_executesql N'SELECT 1'"));

    [Fact]
    public void Text_around_the_call_stays()
    {
        Assert.Equal("USE Sales;\nDECLARE @id INT = 7;\n\nSELECT @id;\nGO", Unwrapped("USE Sales;\nEXEC sp_executesql N'SELECT @id', N'@id int', @id = 7;\nGO"));
        Assert.Null(Unwrapped("SELECT 'sp_executesql'"));
    }
}
