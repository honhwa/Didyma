using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Didyma.Core.Completion;

/// <summary>
/// The user's own aliases: "pattern=alias" pairs separated by ";", where a pattern is a table name
/// or schema.table, "*" stands for any text and "?" for one character, and the first rule that
/// matches wins. An empty alias means the table gets none: "SalesOrderHeader=SOH; *History=H; Log*=".
/// </summary>
public sealed class AliasRules
{
    public static AliasRules None { get; } = new(Array.Empty<(Regex, bool, string)>());

    private readonly IReadOnlyList<(Regex Pattern, bool WithSchema, string Alias)> _rules;

    private AliasRules(IReadOnlyList<(Regex, bool, string)> rules) => _rules = rules;

    public static AliasRules Parse(string? text)
    {
        var rules = new List<(Regex, bool, string)>();
        foreach (var part in (text ?? "").Split(';'))
        {
            var equals = part.IndexOf('=');
            if (equals <= 0) continue;
            var pattern = part.Substring(0, equals).Trim();
            var alias = part.Substring(equals + 1).Trim();
            if (pattern.Length == 0 || alias.Any(c => !(char.IsLetterOrDigit(c) || c == '_'))) continue; // an alias that would need brackets is ignored
            var regex = "^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
            rules.Add((new Regex(regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), pattern.Contains('.'), alias));
        }

        return rules.Count == 0 ? None : new AliasRules(rules);
    }

    /// <summary>The alias a rule gives the table ("" for none), or null when no rule matches.</summary>
    public string? Find(string? schema, string name)
    {
        foreach (var (pattern, withSchema, alias) in _rules)
        {
            if (pattern.IsMatch(withSchema ? $"{schema}.{name}" : name)) return alias;
        }

        return null;
    }
}
