using System.Collections.Generic;
using System.Linq;
using System.Text;
using Didyma.Core.Parsing;

namespace Didyma.Core.Completion;

public static class SqlIdentifier
{
    /// <summary>
    /// The name as it can be written in SQL: bare when it is a regular identifier that is not a
    /// reserved word, otherwise in brackets with any ] doubled. Temp tables (#t, ##t) and table
    /// variables (@t) keep their prefix bare, because [@t] would mean a different object.
    /// </summary>
    public static string Quote(string name)
    {
        if (name.Length > 0 && name[0] == '@')
        {
            return name;
        }

        var body = name.TrimStart('#');
        var prefix = name.Substring(0, name.Length - body.Length);
        if (prefix.Length > 0 && IsRegular(body))
        {
            return name;
        }

        return IsRegular(name) && !SqlKeywords.IsKeyword(name) ? name : "[" + name.Replace("]", "]]") + "]";
    }

    /// <summary>The name in brackets with any ] doubled, whatever it holds, so none of it is read as SQL; "" stays "" (a skipped part).</summary>
    public static string Bracket(string name) => name.Length == 0 ? "" : "[" + name.Replace("]", "]]") + "]";

    /// <summary>
    /// The parts of a dotted name, split at the dots outside a part that starts with [ or ", with
    /// those brackets or quotes removed and their doubling undone; anything else, spaces too, is
    /// taken as written. A skipped part (AeroOps..FlightLeg) is "".
    /// </summary>
    public static IReadOnlyList<string> Parts(string name)
    {
        var parts = new List<StringBuilder> { new() };
        for (var i = 0; i < name.Length; i++)
        {
            var part = parts[parts.Count - 1];
            var c = name[i];
            if (c == '.')
            {
                parts.Add(new StringBuilder());
            }
            else if (part.Length == 0 && c is '[' or '"')
            {
                var close = c == '[' ? ']' : '"';
                while (++i < name.Length)
                {
                    if (name[i] == close)
                    {
                        if (i + 1 < name.Length && name[i + 1] == close) i++; // doubled: one of it, literally
                        else break;
                    }

                    part.Append(name[i]);
                }
            }
            else
            {
                part.Append(c);
            }
        }

        return parts.Select(p => p.ToString()).ToList();
    }

    private static bool IsRegular(string name) =>
        name.Length > 0 &&
        (char.IsLetter(name[0]) || name[0] == '_') &&
        name.All(c => char.IsLetterOrDigit(c) || c == '_');
}
