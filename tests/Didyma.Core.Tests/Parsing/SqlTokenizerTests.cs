using System.Linq;
using Didyma.Core.Parsing;
using Xunit;

namespace Didyma.Core.Tests.Parsing;

public class SqlTokenizerTests
{
    private static TokenKind[] Kinds(string sql) =>
        SqlTokenizer.Tokenize(sql).Where(t => t.Kind != TokenKind.Whitespace).Select(t => t.Kind).ToArray();

    [Fact]
    public void Classifies_keywords_identifiers_and_punctuation()
    {
        Assert.Equal(
            new[] { TokenKind.Keyword, TokenKind.Operator, TokenKind.Keyword, TokenKind.Identifier, TokenKind.Dot, TokenKind.QuotedIdentifier },
            Kinds("select * from dbo.[User]"));
    }

    [Fact]
    public void Tokens_cover_the_whole_text_without_gaps()
    {
        const string sql = "SELECT N'x''y', [a]]b], \"q\" -- c\n/* d /* nested */ e */ @v, @@ROWCOUNT, 1.5e3 FROM #t";
        var tokens = SqlTokenizer.Tokenize(sql);
        var position = 0;
        foreach (var token in tokens)
        {
            Assert.Equal(position, token.Start);
            position += token.Length;
        }

        Assert.Equal(sql.Length, position);
    }

    [Theory]
    [InlineData("'abc", TokenKind.String)]
    [InlineData("/* never closed", TokenKind.Comment)]
    [InlineData("-- line comment", TokenKind.Comment)]
    [InlineData("N'unicode", TokenKind.String)]
    public void Unterminated_tokens_run_to_the_end_without_throwing(string sql, TokenKind kind)
    {
        var token = Assert.Single(SqlTokenizer.Tokenize(sql));
        Assert.Equal(kind, token.Kind);
        Assert.False(token.IsTerminated);
    }

    [Fact]
    public void Unterminated_bracket_stops_at_the_line_end()
    {
        var tokens = SqlTokenizer.Tokenize("from [Ta\nwhere x = 1");
        var bracket = tokens.Single(t => t.Kind == TokenKind.QuotedIdentifier);
        Assert.Equal("[Ta", bracket.Text);
        Assert.False(bracket.IsTerminated);
        Assert.Contains(tokens, t => t.Kind == TokenKind.Keyword && t.Text == "where");
    }

    [Fact]
    public void Bracketed_and_double_quoted_names_are_unescaped()
    {
        var tokens = SqlTokenizer.Tokenize("[a]]b] \"c\"\"d\"").Where(t => t.Kind == TokenKind.QuotedIdentifier).ToArray();
        Assert.Equal("a]b", tokens[0].Name);
        Assert.Equal("c\"d", tokens[1].Name);
    }

    [Fact]
    public void Temp_tables_and_variables_are_names()
    {
        Assert.Equal(new[] { TokenKind.Identifier, TokenKind.Identifier, TokenKind.Variable, TokenKind.Variable },
            Kinds("#t ##g @v @@ROWCOUNT"));
    }
}
