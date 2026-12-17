using System;
using System.Collections.Generic;
using Didyma.Core.Catalog;
using Didyma.Core.Completion;
using Didyma.Core.Navigation;
using Didyma.Core.Scripting;
using Didyma.Core.Tests.Completion;
using Xunit;

namespace Didyma.Core.Tests.Navigation;

public class DefinitionsTests
{
    private sealed class ShopOnly : ICatalogSource
    {
        public IReadOnlyList<string>? Databases => new[] { "Shop" };
        public IReadOnlyList<string>? LinkedServers => Array.Empty<string>();
        public DatabaseCatalog? GetDatabase(string name) => name == "Shop" ? JoinSuggesterTests.Shop() : null;
        public IReadOnlyList<string>? GetLinkedDatabases(string server) => null;
        public DatabaseCatalog? GetLinkedDatabase(string server, string database) => null;
        public IReadOnlyList<ColumnInfo>? GetLinkedColumns(string server, string database, string schema, string table) => null;
    }

    /// <summary>The definition of what is at the last "|" marker; the first "^" marks where a script definition should be.</summary>
    private static Definition? At(string marked)
    {
        var caret = marked.LastIndexOf('|');
        var text = marked.Remove(caret, 1).Replace("^", "");
        caret -= marked.Substring(0, caret).Split('^').Length - 1;
        return Definitions.Find(text, caret, new ShopOnly(), "Shop");
    }

    private static int Expected(string marked) => marked.IndexOf('^') - (marked.IndexOf('|') < marked.IndexOf('^') ? 1 : 0);

    [Theory]
    [InlineData("DECLARE ^@Total MONEY;\nSELECT @To|tal")]
    [InlineData("CREATE TABLE ^#Orders (Id INT);\nGO\nSELECT * FROM #Ord|ers")]
    [InlineData("WITH ^Recent AS (SELECT 1 AS X)\nSELECT * FROM Rec|ent")]
    [InlineData("SELECT O|.Total FROM ^dbo.Orders AS O")]
    [InlineData("DECLARE ^@Codes TABLE (Id INT);\nSELECT * FROM @Co|des")]
    public void Script_declarations_are_found_in_the_script(string marked)
    {
        var definition = Assert.IsType<ScriptDefinition>(At(marked));
        Assert.Equal(Expected(marked), definition.Position);
    }

    [Theory]
    [InlineData("SELECT * FROM dbo.Prod|uct AS P", "Product")]
    [InlineData("SELECT P.Na|me FROM dbo.Product AS P", "Product")]
    [InlineData("SELECT * FROM dbo.Product AS P|", "Product")]
    [InlineData("EXEC dbo.GetPro|duct", "GetProduct")]
    public void Server_objects_are_scripted(string marked, string name)
    {
        var definition = Assert.IsType<ServerDefinition>(At(marked));
        Assert.Equal(name, definition.Object.Name);
        Assert.Equal("Shop", definition.Database);
    }

    [Theory]
    [InlineData("CREATE PROCEDURE dbo.Report AS SELECT 1", "ALTER PROCEDURE dbo.Report AS SELECT 1")]
    [InlineData("/* create the view */\ncreate view dbo.V as select 1", "/* create the view */\nALTER view dbo.V as select 1")]
    [InlineData("CREATE OR ALTER PROC dbo.P AS SELECT 1", "CREATE OR ALTER PROC dbo.P AS SELECT 1")]
    public void Definitions_become_alter(string definition, string expected) =>
        Assert.Equal(expected, Definitions.AsAlter(definition));

    [Fact]
    public void A_table_scripts_its_columns_and_keys()
    {
        var shop = JoinSuggesterTests.Shop();
        var script = TableScript.Create(shop.Find("dbo", "ProductVariant")!, shop.ForeignKeys);
        Assert.Contains("CREATE TABLE dbo.ProductVariant\n(\n", script);
        Assert.Contains("    ProductVariantId INT IDENTITY(1, 1) NOT NULL,\n", script);
        Assert.Contains("CONSTRAINT PK_ProductVariant PRIMARY KEY (ProductVariantId)", script);
        Assert.Contains("CONSTRAINT FK_ProductVariant_Product FOREIGN KEY (ProductId) REFERENCES dbo.Product (ProductId)", script);
    }

    [Theory]
    [InlineData("GO\nALTER PROCEDURE dbo.Refresh|", "ALTER PROCEDURE dbo.Refresh", 'h')]
    [InlineData("  alter view [sales].[Recent Orders]  |\r\nGO", "alter view [sales].[Recent Orders]", ']')]
    [InlineData("ALTER FUNCTION Totals|", "ALTER FUNCTION Totals", 's')]
    public void Alter_header_alone_on_its_line_is_the_tab_target(string marked, string header, char last)
    {
        var caret = marked.IndexOf('|');
        var text = marked.Remove(caret, 1);
        var target = Definitions.AlterTarget(text, caret);
        Assert.NotNull(target);
        Assert.Equal(header, text.Substring(target!.Value.Start, target.Value.Length));
        Assert.Equal(last, text[target.Value.Name]);
    }

    [Theory]
    [InlineData("ALTER TABLE dbo.Orders|")]
    [InlineData("ALTER PROCEDURE dbo.Refresh| AS")]
    [InlineData("SELECT 1; ALTER VIEW dbo.V|")]
    [InlineData("ALTER PROCEDURE |")]
    public void Anything_else_is_not(string marked) =>
        Assert.Null(Definitions.AlterTarget(marked.Remove(marked.IndexOf('|'), 1), marked.IndexOf('|')));
}
