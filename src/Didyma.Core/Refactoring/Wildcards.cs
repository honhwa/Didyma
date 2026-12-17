using System.Collections.Generic;
using System.Linq;
using Didyma.Core.Completion;
using Didyma.Core.Expansion;
using Didyma.Core.Parsing;

namespace Didyma.Core.Refactoring;

/// <summary>Every select-list * in a text written out as its columns, as Tab does for one.</summary>
public static class Wildcards
{
    private static readonly TabOptions StarsOnly = new(Star: true, Insert: false, Snippets: false, Exec: false);

    /// <summary>One edit per * that can be expanded, against the original text, last first so they apply in order.</summary>
    public static IReadOnlyList<TextEdit> ExpandAll(string text, ICatalogSource catalog, string? database) =>
        SqlTokenizer.Tokenize(text)
            .Where(t => t.Kind == TokenKind.Operator && t.Text == "*")
            .Select(t => TabExpander.TryExpand(text, t.End, catalog, database, options: StarsOnly))
            .Where(e => e is not null)
            .Select(e => e!)
            .GroupBy(e => e.Start)
            .Select(g => g.First())
            .OrderByDescending(e => e.Start)
            .ToList();
}
