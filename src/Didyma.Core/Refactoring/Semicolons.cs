using System.Collections.Generic;
using System.Linq;
using System.Text;
using Didyma.Core.Navigation;
using Didyma.Core.Parsing;

namespace Didyma.Core.Refactoring;

/// <summary>
/// Adds the semicolons T-SQL statements should end with: after every simple statement, also the
/// ones inside BEGIN … END, IF, WHILE, TRY … CATCH and module bodies, but never after the blocks
/// themselves, where one may not be allowed (END TRY;).
/// </summary>
public static class Semicolons
{
    /// <summary>Where a semicolon is missing, in ascending order.</summary>
    public static IReadOnlyList<int> Missing(string text)
    {
        var ends = SqlTokenizer.Tokenize(text).Where(t => !t.IsTrivia).ToDictionary(t => t.End, t => t);
        return StatementSplitter.Flatten(StatementSplitter.Split(text))
            .Where(s => s.Children.Count == 0 && ends.TryGetValue(s.End, out var last) && last.Kind != TokenKind.Semicolon)
            .Select(s => s.End)
            .Distinct()
            .OrderBy(p => p)
            .ToList();
    }

    public static string Add(string text)
    {
        var sb = new StringBuilder(text);
        foreach (var position in Missing(text).Reverse()) sb.Insert(position, ';');
        return sb.ToString();
    }
}
