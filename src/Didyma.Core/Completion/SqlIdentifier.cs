using System.Linq;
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

    private static bool IsRegular(string name) =>
        name.Length > 0 &&
        (char.IsLetter(name[0]) || name[0] == '_') &&
        name.All(c => char.IsLetterOrDigit(c) || c == '_');
}
