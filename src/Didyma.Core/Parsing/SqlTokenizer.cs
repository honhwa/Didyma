using System.Collections.Generic;

namespace Didyma.Core.Parsing;

public enum TokenKind
{
    Whitespace,
    Comment,
    String,
    Number,
    Identifier,
    QuotedIdentifier,
    Keyword,
    Variable,
    Dot,
    Comma,
    Semicolon,
    OpenParen,
    CloseParen,
    Operator,
    Unknown,
}

/// <param name="IsTerminated">False for a string, comment or quoted name that runs to the end of the text.</param>
public sealed record Token(TokenKind Kind, int Start, int Length, string Text, bool IsTerminated = true)
{
    public int End => Start + Length;

    /// <summary>The name an identifier stands for: brackets or quotes removed and escapes undone.</summary>
    public string Name
    {
        get
        {
            if (Kind != TokenKind.QuotedIdentifier)
            {
                return Text;
            }

            var close = Text[0] == '[' ? ']' : '"';
            var inner = Text.Substring(1, Text.Length - (IsTerminated ? 2 : 1));
            return inner.Replace(new string(close, 2), close.ToString());
        }
    }

    public bool IsKeyword(string word) => Kind == TokenKind.Keyword && string.Equals(Text, word, System.StringComparison.OrdinalIgnoreCase);

    public bool IsName => Kind is TokenKind.Identifier or TokenKind.QuotedIdentifier;

    public bool IsTrivia => Kind is TokenKind.Whitespace or TokenKind.Comment;
}

/// <summary>
/// A forgiving T-SQL lexer for text that is being typed. It never throws: anything unfinished
/// becomes an unterminated token, and the tokens always cover the whole text.
/// </summary>
public static class SqlTokenizer
{
    public static IReadOnlyList<Token> Tokenize(string text)
    {
        var tokens = new List<Token>();
        var i = 0;
        while (i < text.Length)
        {
            var start = i;
            var c = text[i];
            var kind = TokenKind.Unknown;
            var terminated = true;

            if (char.IsWhiteSpace(c))
            {
                while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
                kind = TokenKind.Whitespace;
            }
            else if (c == '-' && Peek(text, i + 1) == '-')
            {
                while (i < text.Length && text[i] != '\n' && text[i] != '\r') i++;
                kind = TokenKind.Comment;
                // A line comment is still open at the end of its line: the caret there is inside it.
                terminated = false;
            }
            else if (c == '/' && Peek(text, i + 1) == '*')
            {
                terminated = SkipBlockComment(text, ref i);
                kind = TokenKind.Comment;
            }
            else if (c == '\'' || ((c == 'N' || c == 'n') && Peek(text, i + 1) == '\''))
            {
                i += c == '\'' ? 1 : 2;
                terminated = SkipQuoted(text, ref i, '\'', stopAtLineEnd: false);
                kind = TokenKind.String;
            }
            else if (c == '[')
            {
                i++;
                terminated = SkipQuoted(text, ref i, ']', stopAtLineEnd: true);
                kind = TokenKind.QuotedIdentifier;
            }
            else if (c == '"')
            {
                i++;
                terminated = SkipQuoted(text, ref i, '"', stopAtLineEnd: true);
                kind = TokenKind.QuotedIdentifier;
            }
            else if (c == '@')
            {
                i++;
                while (i < text.Length && IsNameChar(text[i])) i++;
                kind = TokenKind.Variable;
            }
            else if (char.IsDigit(c) || (c == '.' && char.IsDigit(Peek(text, i + 1))))
            {
                SkipNumber(text, ref i);
                kind = TokenKind.Number;
            }
            else if (IsNameStart(c))
            {
                while (i < text.Length && IsNameChar(text[i])) i++;
                kind = SqlKeywords.IsKeyword(text.Substring(start, i - start)) ? TokenKind.Keyword : TokenKind.Identifier;
            }
            else
            {
                i++;
                kind = c switch
                {
                    '.' => TokenKind.Dot,
                    ',' => TokenKind.Comma,
                    ';' => TokenKind.Semicolon,
                    '(' => TokenKind.OpenParen,
                    ')' => TokenKind.CloseParen,
                    _ => TokenKind.Operator,
                };
            }

            tokens.Add(new Token(kind, start, i - start, text.Substring(start, i - start), terminated));
        }

        return tokens;
    }

    private static char Peek(string text, int index) => index < text.Length ? text[index] : '\0';

    private static bool IsNameStart(char c) => char.IsLetter(c) || c == '_' || c == '#';

    private static bool IsNameChar(char c) => char.IsLetterOrDigit(c) || c is '_' or '#' or '$' or '@';

    /// <summary>T-SQL block comments nest. Returns false when the text ends first.</summary>
    private static bool SkipBlockComment(string text, ref int i)
    {
        var depth = 0;
        while (i < text.Length)
        {
            if (text[i] == '/' && Peek(text, i + 1) == '*')
            {
                depth++;
                i += 2;
            }
            else if (text[i] == '*' && Peek(text, i + 1) == '/')
            {
                depth--;
                i += 2;
                if (depth == 0) return true;
            }
            else
            {
                i++;
            }
        }

        return false;
    }

    /// <summary>Skips to after the closing quote; a doubled quote is an escape. Returns false when unterminated.</summary>
    private static bool SkipQuoted(string text, ref int i, char close, bool stopAtLineEnd)
    {
        while (i < text.Length)
        {
            var c = text[i];
            if (c == close)
            {
                if (Peek(text, i + 1) == close)
                {
                    i += 2;
                    continue;
                }

                i++;
                return true;
            }

            // A name never spans lines in practice; stopping keeps one stray '[' from eating the script.
            if (stopAtLineEnd && (c == '\n' || c == '\r')) return false;
            i++;
        }

        return false;
    }

    private static void SkipNumber(string text, ref int i)
    {
        while (i < text.Length && (char.IsDigit(text[i]) || text[i] == '.')) i++;
        if (i < text.Length && (text[i] == 'e' || text[i] == 'E'))
        {
            var j = i + 1;
            if (j < text.Length && (text[j] == '+' || text[j] == '-')) j++;
            if (j < text.Length && char.IsDigit(text[j]))
            {
                i = j;
                while (i < text.Length && char.IsDigit(text[i])) i++;
            }
        }
    }
}
