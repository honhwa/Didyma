using Didyma.Core.Assistant;
using Xunit;

namespace Didyma.Core.Tests.Assistant;

public class CodeMaskTests
{
    [Theory]
    [InlineData("SELECT 1", "SELECT 1")]
    [InlineData("SET @x = 'O''Neil' + 'b'", "SET @x = '…' + '…'")]
    [InlineData("SET @x = 'a\nb\nc' + 1", "SET @x = '…'\n\n + 1")]
    [InlineData("SET @x = \"a\nb\" + 1", "SET @x = '…'\n + 1")]
    [InlineData("SELECT [it's], [a]]'b] FROM t WHERE c = 'x'", "SELECT [it's], [a]]'b] FROM t WHERE c = '…'")]
    [InlineData("SELECT 1 -- plain\nFROM t", "SELECT 1 -- plain\nFROM t")]
    [InlineData("SELECT 1 -- don't 'x' y\nFROM t WHERE a = 'b'", "SELECT 1 -- don'…'\nFROM t WHERE a = '…'")]
    [InlineData("/* a /* b */ isn't\n'x' */ SELECT 'y'", "/* a /* b */ isn'…'\n SELECT '…'")]
    [InlineData("SELECT '-- no comment' + 'x'", "SELECT '…' + '…'")]
    [InlineData("SELECT 'never closed\nsecret", "SELECT '…'\n")]
    [InlineData("/* never closed 'secret", "/* never closed '…'")]
    [InlineData("SELECT [never closed + 'secret'", "SELECT [never closed + '…'")]
    [InlineData("SELECT 1 -", "SELECT 1 -")]
    [InlineData("", "")]
    public void Strings_are_hidden_and_lines_stay(string code, string expected) => Assert.Equal(expected, CodeMask.Strings(code));
}