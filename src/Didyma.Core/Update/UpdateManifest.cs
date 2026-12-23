using System;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Didyma.Core.Update;

/// <summary>
/// What a release says about itself in its <c>update.json</c>: its version, and the size and SHA-256 of its setup
/// program. It names no address: where the setup program comes from follows from the version alone.
/// </summary>
public sealed record UpdateManifest(Version Version, long Size, string Sha256)
{
    /// <summary>The most a setup program may weigh; the real one is under 2 MB.</summary>
    public const long MaxSize = 100 * 1024 * 1024;

    /// <summary>The newest release's manifest: GitHub sends /releases/latest/download/… to that release.</summary>
    public static Uri LatestUrl(string repository) => new(repository + "/releases/latest/download/update.json");

    public Uri SetupUrl(string repository) => new($"{repository}/releases/download/v{Version}/Didyma-Setup.exe");

    public bool IsNewerThan(string installed) => Version.TryParse(installed, out var have) && Version > have;

    /// <summary>Whether this is the setup program the release names, byte for byte.</summary>
    public bool Matches(byte[] setup)
    {
        if (setup.LongLength != Size) return false;
        using var sha = SHA256.Create();
        return BitConverter.ToString(sha.ComputeHash(setup)).Replace("-", "").Equals(Sha256, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Reads an update.json; throws <see cref="FormatException"/> when it is not one.</summary>
    public static UpdateManifest Parse(string json)
    {
        try
        {
            var o = JObject.Parse(json);
            // Three plain numbers: the version becomes part of an address and a file name.
            var version = o["version"] is JValue { Type: JTokenType.String, Value: string v } && Regex.IsMatch(v, @"\A[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}\z")
                ? new Version(v)
                : throw new FormatException("The update information has no version.");
            var sha256 = o["sha256"] is JValue { Type: JTokenType.String, Value: string s } && Regex.IsMatch(s, @"\A[0-9a-fA-F]{64}\z")
                ? s.ToLowerInvariant()
                : throw new FormatException("The update information has no SHA-256.");
            var size = o["size"] is JValue { Type: JTokenType.Integer, Value: long and > 0 and <= MaxSize and var bytes }
                ? bytes
                : throw new FormatException("The update information has no size.");
            return new UpdateManifest(version, size, sha256);
        }
        catch (JsonException ex)
        {
            throw new FormatException("The update information is not JSON.", ex);
        }
    }
}
