using Didyma.Core.Navigation;
using Xunit;

namespace Didyma.Core.Tests.Navigation;

public class KeywordPairsTests
{
    private const string Script =
        "BEGIN TRY\n" +
        "    BEGIN TRAN\n" +
        "    IF @Id > 0\n" +
        "    BEGIN\n" +
        "        SELECT CASE WHEN @Id = 1 THEN 'one' ELSE 'more' END\n" +
        "    END\n" +
        "    COMMIT\n" +
        "END TRY\n" +
        "BEGIN CATCH\n" +
        "    ROLLBACK\n" +
        "END CATCH";

    /// <summary>The pair at <paramref name="caret"/>: its two keywords and where the jump lands.</summary>
    private static (string Open, string Close, int Lands)? Pair(string text, int caret)
    {
        var pair = KeywordPairs.At(text, caret);
        return pair is null ? null
            : (text.Substring(pair.Open.Start, pair.Open.Length), text.Substring(pair.Close.Start, pair.Close.Length), pair.PartnerOf(caret));
    }

    [Fact]
    public void Begin_try_pairs_with_end_try()
    {
        Assert.Equal(("BEGIN TRY", "END TRY", Script.IndexOf("END TRY")), Pair(Script, 0));
    }

    [Fact]
    public void End_catch_jumps_back_to_begin_catch_from_just_after_it()
    {
        Assert.Equal(("BEGIN CATCH", "END CATCH", Script.IndexOf("BEGIN CATCH")), Pair(Script, Script.Length));
    }

    [Fact]
    public void Case_pairs_with_its_own_end()
    {
        Assert.Equal(("CASE", "END", Script.IndexOf("END\n")), Pair(Script, Script.IndexOf("CASE") + 2));
    }

    [Fact]
    public void A_block_skips_the_end_of_a_case_inside_it()
    {
        Assert.Equal(("BEGIN", "END", Script.IndexOf("    END\n") + 4), Pair(Script, Script.IndexOf("    BEGIN\n") + 6));
    }

    [Fact]
    public void Begin_tran_is_not_a_block()
    {
        Assert.Null(Pair(Script, Script.IndexOf("BEGIN TRAN") + 1));
    }

    [Fact]
    public void Pairs_do_not_cross_a_go()
    {
        Assert.Null(Pair("BEGIN\nSELECT 1\nGO\nEND", 1));
    }
}
