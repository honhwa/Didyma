using System;
using System.Text.RegularExpressions;

namespace Didyma.Core.Safety;

public enum ServerEnvironment
{
    Production,
    Test,
    Development,
    Sandbox,
}

/// <summary>
/// Tells which environment a server and database belong to, from rules like
/// <c>*prod*=Production; srv-01/Sales*=Test</c>: "pattern=Environment" separated by ";" or new
/// lines. A pattern is a server name, or "server/database" to match the database as well; "*"
/// stands for any run of characters and "?" for one, case ignored. The first rule that matches
/// wins, so specific rules go first. Rules that do not parse are skipped.
/// </summary>
public static class EnvironmentRules
{
    public static ServerEnvironment? Match(string? rules, string server, string? database)
    {
        foreach (var rule in (rules ?? "").Split(';', '\n'))
        {
            var equals = rule.LastIndexOf('=');
            var name = equals > 0 ? rule.Substring(equals + 1).Trim() : "";
            // Letters only: Enum.TryParse also takes numbers.
            if (name.Length == 0 || !char.IsLetter(name[0]) || !Enum.TryParse<ServerEnvironment>(name, ignoreCase: true, out var environment)) continue;

            var pattern = rule.Substring(0, equals).Trim();
            var slash = pattern.IndexOf('/');
            var serverPattern = slash < 0 ? pattern : pattern.Substring(0, slash);
            if (serverPattern.Length == 0 || !Like(server, serverPattern)) continue;
            if (slash >= 0 && !Like(database ?? "", pattern.Substring(slash + 1))) continue;
            return environment;
        }

        return null;
    }

    private static bool Like(string text, string pattern) =>
        Regex.IsMatch(text, "^" + Regex.Escape(pattern.Trim()).Replace(@"\*", ".*").Replace(@"\?", ".") + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
