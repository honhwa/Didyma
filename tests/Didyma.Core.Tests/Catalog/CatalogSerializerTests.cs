using System.IO;
using System.Linq;
using Didyma.Core.Catalog;
using Didyma.Core.Tests.Completion;
using Xunit;

namespace Didyma.Core.Tests.Catalog;

public class CatalogSerializerTests
{
    [Fact]
    public void A_catalog_round_trips()
    {
        var original = new DatabaseCatalog("Shop",
            JoinSuggesterTests.Shop().Objects
                .Select((o, i) => o with { RowCount = i == 0 ? null : i * 1000L })
                .Append(new DbObject("sales", "Order Line", ObjectKind.Table, new[]
                {
                    new ColumnInfo("Id", "INT", false, true, true),
                    new ColumnInfo("Version", "TIMESTAMP", false, false, false, Insertable: false),
                    new ColumnInfo("Note", "NVARCHAR(MAX)", true, false, false, Description: "Free text from the customer."),
                    new ColumnInfo("Email", "NVARCHAR(200)", true, false, false, Classification: new Classification("Confidential", "Contact Info", 20)),
                    new ColumnInfo("Phone", "VARCHAR(30)", true, false, false, Description: "Mobile first.", Classification: new Classification(null, "Contact Info", null)),
                }, Owner: "sales_owner", Description: "One row per order line."))
                .Append(new DbObject("dbo", "GetOrders", ObjectKind.Procedure, new ColumnInfo[0], null,
                    new[] { new ParameterInfo("@From", "DATE", false, "First day, inclusive."), new ParameterInfo("@Total", "MONEY", true) }, "dbo"))
                .ToList(),
            JoinSuggesterTests.Shop().ForeignKeys);

        using var stream = new MemoryStream();
        CatalogSerializer.Write(stream, original);
        stream.Position = 0;
        var copy = CatalogSerializer.Read(stream)!;

        Assert.Equal(original.Name, copy.Name);
        Assert.Equal(original.Objects.Count, copy.Objects.Count);
        for (var i = 0; i < original.Objects.Count; i++)
        {
            Assert.Equal(original.Objects[i] with { Columns = null!, Parameters = null }, copy.Objects[i] with { Columns = null!, Parameters = null });
            Assert.Equal(original.Objects[i].Columns, copy.Objects[i].Columns);
            Assert.Equal(original.Objects[i].Parameters, copy.Objects[i].Parameters);
        }

        var fk = Assert.Single(copy.ForeignKeys);
        Assert.Equal(original.ForeignKeys[0] with { Columns = null! }, fk with { Columns = null! });
        Assert.Equal(original.ForeignKeys[0].Columns, fk.Columns);
        Assert.NotNull(copy.Find("sales", "order line"));
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 9, 0, 0, 0 })]
    [InlineData(new byte[] { 1, 0, 0, 0, 3 })]
    [InlineData(new byte[] { 2, 0, 0, 0, 3 })]
    [InlineData(new byte[] { 3, 0, 0, 0, 3 })]
    public void Unreadable_or_older_files_read_as_null(byte[] bytes) => Assert.Null(CatalogSerializer.Read(new MemoryStream(bytes)));

    [Fact]
    public void File_names_are_safe_and_case_insensitive()
    {
        Assert.Equal(CatalogSerializer.FileNameFor(@"SRV\INST:Db"), CatalogSerializer.FileNameFor(@"srv\inst:db"));
        Assert.Matches("^[0-9a-f]+$", CatalogSerializer.FileNameFor(@"SRV\INST:Db é"));
    }
}
