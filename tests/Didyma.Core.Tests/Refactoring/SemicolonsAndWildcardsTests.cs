using System;
using System.Collections.Generic;
using Didyma.Core.Catalog;
using Didyma.Core.Completion;
using Didyma.Core.Refactoring;
using Didyma.Core.Tests.Completion;
using Xunit;

namespace Didyma.Core.Tests.Refactoring;

public class SemicolonsAndWildcardsTests
{
    [Theory]
    [InlineData("SELECT 1\nSELECT 2", "SELECT 1;\nSELECT 2;")]
    [InlineData("SELECT 1;\nUPDATE dbo.T SET x = 1 -- note\nGO\nPRINT 'x'", "SELECT 1;\nUPDATE dbo.T SET x = 1; -- note\nGO\nPRINT 'x';")]
    [InlineData("IF @x = 1\n    PRINT 'a'\nELSE\n    PRINT 'b'", "IF @x = 1\n    PRINT 'a';\nELSE\n    PRINT 'b';")]
    [InlineData("BEGIN TRY\n    SELECT 1\nEND TRY\nBEGIN CATCH\n    SELECT 2\nEND CATCH", "BEGIN TRY\n    SELECT 1;\nEND TRY\nBEGIN CATCH\n    SELECT 2;\nEND CATCH")]
    [InlineData("SELECT 1\nWITH Cte AS (SELECT 1 AS X) SELECT * FROM Cte", "SELECT 1;\nWITH Cte AS (SELECT 1 AS X) SELECT * FROM Cte;")]
    public void Semicolons_are_added_after_simple_statements(string text, string expected) =>
        Assert.Equal(expected, Semicolons.Add(text));

    private sealed class ShopOnly : ICatalogSource
    {
        public IReadOnlyList<string>? Databases => new[] { "Shop" };
        public IReadOnlyList<string>? LinkedServers => Array.Empty<string>();
        public DatabaseCatalog? GetDatabase(string name) => name == "Shop" ? JoinSuggesterTests.Shop() : null;
        public IReadOnlyList<string>? GetLinkedDatabases(string server) => null;
        public DatabaseCatalog? GetLinkedDatabase(string server, string database) => null;
        public IReadOnlyList<ColumnInfo>? GetLinkedColumns(string server, string database, string schema, string table) => null;
    }

    [Fact]
    public void Every_star_is_expanded_and_count_star_is_left_alone()
    {
        var text = "SELECT * FROM dbo.Color;\nSELECT COUNT(*), ColorId * 2 FROM dbo.Color;\nSELECT C.* FROM dbo.Color AS C;";
        var edits = Wildcards.ExpandAll(text, new ShopOnly(), "Shop");
        Assert.Equal(2, edits.Count);
        foreach (var e in edits) text = text.Remove(e.Start, e.Length).Insert(e.Start, e.NewText);
        Assert.DoesNotContain("SELECT * FROM", text);
        Assert.Contains("COUNT(*), ColorId * 2 FROM", text);
        Assert.Contains("C.ColorId", text);
    }
}
