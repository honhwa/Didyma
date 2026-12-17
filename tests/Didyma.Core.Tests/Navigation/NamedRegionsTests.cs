using System.Linq;
using Didyma.Core.Navigation;
using Xunit;

namespace Didyma.Core.Tests.Navigation;

public class NamedRegionsTests
{
    [Fact]
    public void Regions_nest_and_keep_their_names()
    {
        const string sql =
            "--region Orders\n" +
            "SELECT * FROM dbo.Orders;\n" +
            "--REGION   Totals by day  \n" +
            "SELECT 1;\n" +
            "--endregion\n" +
            "--endregion";
        var regions = NamedRegions.Find(sql).OrderBy(r => r.Start).ToList();
        Assert.Equal(2, regions.Count);
        Assert.Equal(("Orders", 0, sql.Length), (regions[0].Name, regions[0].Start, regions[0].End));
        Assert.Equal("Totals by day", regions[1].Name);
        Assert.Equal("--endregion", sql.Substring(regions[1].End - "--endregion".Length, "--endregion".Length));
        Assert.True(regions[1].End < regions[0].End);
    }

    [Fact]
    public void Markers_inside_strings_block_comments_or_other_words_do_not_count()
    {
        const string sql =
            "SELECT '--region a';\n" +
            "/* --region b */\n" +
            "--regional sales\n" +
            "--region\n" +
            "SELECT 1;\n" +
            "--endregion\n" +
            "--endregion";
        var region = Assert.Single(NamedRegions.Find(sql));
        Assert.Equal("", region.Name);
        Assert.Equal(sql.IndexOf("--region\n"), region.Start);
    }
}
