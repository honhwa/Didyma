using System.Collections.Generic;
using System.Linq;
using Didyma.Core.Parsing;

namespace Didyma.Core.Navigation;

/// <summary>In "INSERT INTO t (a, b) VALUES (1, 2)": a column and the value that goes into it.</summary>
public static class InsertPairs
{
    /// <summary>
    /// Where the partner of the column or value at the caret starts: a column's value in the first
    /// VALUES row, a value's column. Null outside an INSERT's column list and VALUES rows.
    /// </summary>
    public static int? PartnerOf(string text, int caret)
    {
        if (StatementSplitter.At(text, caret) is not { } statement) return null;
        var tokens = SqlTokenizer.Tokenize(text)
            .Where(t => !t.IsTrivia && t.Start >= statement.Start && t.End <= statement.End)
            .ToList();
        var insert = tokens.FindIndex(t => t.IsKeyword("INSERT"));
        if (insert < 0) return null;
        var open = tokens.FindIndex(insert, t => t.Kind == TokenKind.OpenParen);
        if (open < 0) return null;
        var columns = Items(tokens, open, out var close);
        if (close + 1 >= tokens.Count || !tokens[close + 1].IsKeyword("VALUES")) return null;

        var rows = new List<List<(int Start, int End)>>();
        for (var i = close + 2; i < tokens.Count && tokens[i].Kind == TokenKind.OpenParen;)
        {
            rows.Add(Items(tokens, i, out var end));
            i = end + 2; // past ")" and ","
            if (end + 1 >= tokens.Count || tokens[end + 1].Kind != TokenKind.Comma) break;
        }

        var column = columns.FindIndex(c => caret >= c.Start && caret <= c.End);
        if (column >= 0) return rows.Count > 0 && column < rows[0].Count ? rows[0][column].Start : null;
        foreach (var row in rows)
        {
            var value = row.FindIndex(v => caret >= v.Start && caret <= v.End);
            if (value >= 0) return value < columns.Count ? columns[value].Start : null;
        }

        return null;
    }

    /// <summary>The comma-separated items inside the parentheses that open at <paramref name="open"/>, as text spans.</summary>
    private static List<(int Start, int End)> Items(List<Token> tokens, int open, out int close)
    {
        var items = new List<(int, int)>();
        var first = -1;
        var depth = 0;
        for (close = open; close < tokens.Count; close++)
        {
            var token = tokens[close];
            if (token.Kind == TokenKind.OpenParen && depth++ == 0) continue;
            if (token.Kind == TokenKind.CloseParen && --depth == 0) break;
            if (depth == 1 && token.Kind == TokenKind.Comma)
            {
                if (first >= 0) items.Add((tokens[first].Start, tokens[close - 1].End));
                first = -1;
                continue;
            }

            if (first < 0) first = close;
        }

        if (first >= 0) items.Add((tokens[first].Start, tokens[close - 1].End));
        return items;
    }
}
