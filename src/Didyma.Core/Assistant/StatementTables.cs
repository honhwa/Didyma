using System;
using System.Collections.Generic;
using System.Linq;
using Didyma.Core.Parsing;

namespace Didyma.Core.Assistant;

/// <summary>The tables a script reads, for masking classified columns in its results.</summary>
public static class StatementTables
{
    private static readonly HashSet<string> Starters = new(StringComparer.OrdinalIgnoreCase) { "SELECT", "UPDATE", "DELETE", "INSERT", "MERGE" };

    /// <summary>
    /// The names after FROM, JOIN and APPLY (and in comma lists and DML targets) of every query and
    /// subquery in <paramref name="sql"/>, as written ("[crm].[Booking]", "AeroOpsArchive..FlightLeg"),
    /// each once, in the order their queries start. CTE names, variables and temp tables are included.
    /// </summary>
    public static IReadOnlyList<string> Referenced(string sql)
    {
        var sig = SqlTokenizer.Tokenize(sql).Where(t => !t.IsTrivia).ToList();
        var names = new List<string>();
        for (var i = 0; i < sig.Count; i++)
        {
            if (sig[i].Kind != TokenKind.Keyword || !Starters.Contains(sig[i].Text)) continue;
            foreach (var table in ContextAnalyzer.TablesOf(sig, i))
            {
                var name = sql.Substring(table.Position, table.End - table.Position);
                if (!names.Contains(name, StringComparer.OrdinalIgnoreCase)) names.Add(name);
            }
        }

        return names;
    }
}
