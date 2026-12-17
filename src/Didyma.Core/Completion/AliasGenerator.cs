using System;
using System.Collections.Generic;
using System.Linq;
using Didyma.Core.Matching;
using Didyma.Core.Parsing;

namespace Didyma.Core.Completion;

/// <summary>Upper-case initials as a table alias: ProductVariant → PV.</summary>
public static class AliasGenerator
{
    /// <summary>
    /// A used alias is numbered from 2 (PV2); a reserved word from 1 (OrderNumber → ON1), so the
    /// alias never needs brackets. <paramref name="usedAliases"/> is compared case-insensitively.
    /// </summary>
    /// <param name="rules">The user's own aliases win over initials; "" from a rule means no alias.</param>
    public static string Create(string objectName, IEnumerable<string> usedAliases, bool upperCase = true, AliasRules? rules = null, string? schema = null)
    {
        var used = new HashSet<string>(usedAliases, StringComparer.OrdinalIgnoreCase);
        if (rules?.Find(schema, objectName) is { } ruled)
        {
            return ruled.Length == 0 || !used.Contains(ruled) ? ruled : FirstFree(ruled, 2, used);
        }

        var words = NameWords.Split(objectName);
        var alias = words.Count == 0 ? "T" : string.Concat(words.Select(w => char.ToUpperInvariant(w[0])));
        if (!upperCase) alias = alias.ToLowerInvariant();

        if (SqlKeywords.IsKeyword(alias))
        {
            return FirstFree(alias, 1, used);
        }

        return used.Contains(alias) ? FirstFree(alias, 2, used) : alias;
    }

    private static string FirstFree(string alias, int from, HashSet<string> used)
    {
        for (var n = from; ; n++)
        {
            var candidate = alias + n;
            if (!used.Contains(candidate)) return candidate;
        }
    }
}
