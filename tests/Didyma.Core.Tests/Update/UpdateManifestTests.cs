using System;
using System.Text;
using Didyma.Core.Update;
using Xunit;

namespace Didyma.Core.Tests.Update;

public class UpdateManifestTests
{
    private const string Repository = "https://github.com/umutkocak/Didyma";
    private static readonly string Hash = new('A', 64);

    private static string Json(string version = "1.5.0", string? sha256 = null, string size = "1600512") =>
        "{\"version\":\"" + version + "\",\"size\":" + size + ",\"sha256\":\"" + (sha256 ?? Hash) + "\"}";

    [Fact]
    public void A_release_names_its_version_size_and_hash()
    {
        var update = UpdateManifest.Parse(Json());

        Assert.Equal(new Version(1, 5, 0), update.Version);
        Assert.Equal(1600512, update.Size);
        Assert.Equal(new string('a', 64), update.Sha256);
        Assert.Equal(Repository + "/releases/download/v1.5.0/Didyma-Setup.exe", update.SetupUrl(Repository).ToString());
        Assert.Equal(Repository + "/releases/latest/download/update.json", UpdateManifest.LatestUrl(Repository).ToString());
    }

    [Theory]
    [InlineData("1.4.0", true)]
    [InlineData("1.4.9", true)]
    [InlineData("1.5.0", false)]
    [InlineData("1.10.0", false)]
    [InlineData("2.0.0", false)]
    [InlineData("not a version", false)]
    public void Only_a_higher_version_is_an_update(string installed, bool newer) => Assert.Equal(newer, UpdateManifest.Parse(Json()).IsNewerThan(installed));

    [Theory]
    [InlineData("")]
    [InlineData("<html>Not Found</html>")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"version\":150,\"size\":1,\"sha256\":\"x\"}")]
    public void Anything_else_is_refused(string json) => Assert.Throws<FormatException>(() => UpdateManifest.Parse(json));

    [Theory]
    [InlineData("1.5")]
    [InlineData("1.5.0.1")]
    [InlineData("1.5.0/../../evil")]
    [InlineData("v1.5.0")]
    [InlineData("1.5.0\\n")]
    public void A_version_is_three_plain_numbers(string version) => Assert.Throws<FormatException>(() => UpdateManifest.Parse(Json(version)));

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("\"12\"")]
    [InlineData("104857601")]
    [InlineData("99999999999999999999999")]
    public void A_size_is_sensible(string size) => Assert.Throws<FormatException>(() => UpdateManifest.Parse(Json(size: size)));

    [Fact]
    public void Only_the_setup_program_the_release_names_matches()
    {
        // The SHA-256 of "abc", from FIPS 180-2.
        var update = UpdateManifest.Parse(Json(sha256: "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD", size: "3"));

        Assert.True(update.Matches(Encoding.ASCII.GetBytes("abc")));
        Assert.False(update.Matches(Encoding.ASCII.GetBytes("abd")));
        Assert.False(update.Matches(Encoding.ASCII.GetBytes("abcd")));
        Assert.False(update.Matches(Array.Empty<byte>()));
    }

    [Fact]
    public void A_hash_is_64_hex_digits()
    {
        Assert.Throws<FormatException>(() => UpdateManifest.Parse(Json(sha256: new string('a', 63))));
        Assert.Throws<FormatException>(() => UpdateManifest.Parse(Json(sha256: new string('g', 64))));
    }
}
