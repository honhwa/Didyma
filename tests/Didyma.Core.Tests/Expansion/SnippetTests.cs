using System;
using System.Collections.Generic;
using System.Linq;
using Didyma.Core.Catalog;
using Didyma.Core.Completion;
using Didyma.Core.Expansion;
using Didyma.Core.Snippets;
using Xunit;

namespace Didyma.Core.Tests.Expansion;

public class SnippetTests
{
    private sealed class NoCatalog : ICatalogSource
    {
        public IReadOnlyList<string>? Databases => Array.Empty<string>();
        public IReadOnlyList<string>? LinkedServers => Array.Empty<string>();
        public DatabaseCatalog? GetDatabase(string name) => null;
        public IReadOnlyList<string>? GetLinkedDatabases(string server) => null;
        public DatabaseCatalog? GetLinkedDatabase(string server, string database) => null;
        public IReadOnlyList<ColumnInfo>? GetLinkedColumns(string server, string database, string schema, string table) => null;
    }

    private static string? Expand(string sql)
    {
        var caret = sql.IndexOf('|');
        var text = sql.Remove(caret, 1);
        var edit = TabExpander.TryExpand(text, caret, new NoCatalog(), null, DefaultSnippets.All);
        if (edit is null) return null;
        return text.Remove(edit.Start, edit.Length).Insert(edit.Start, edit.NewText).Insert(edit.SelectionStart, "|");
    }

    [Fact]
    public void Name_then_tab_writes_the_body_and_starts_at_its_first_field() =>
        Assert.Equal("DROP TABLE IF EXISTS #|Temp;\nCREATE TABLE #Temp\n(\n    Id INT NOT NULL\n);", Expand("createtemp|"));

    [Fact]
    public void Body_lines_keep_the_indent_of_the_line()
    {
        Assert.Equal("    BEGIN TRY\n        |\n    END TRY\n    BEGIN CATCH\n        THROW;\n    END CATCH;", Expand("    TryCatch|"));
    }

    [Fact]
    public void Crlf_documents_get_crlf_bodies() =>
        Assert.Equal("x\r\nSELECT COUNT(*) FROM |", Expand("x\r\nscf|"));

    [Theory]
    [InlineData("xcreatetemp|")]
    [InlineData("createtemp|x")]
    [InlineData("nosuchsnippet|")]
    [InlineData("dbo.cte|")]
    public void Only_a_whole_known_word(string sql) => Assert.Null(Expand(sql));

    [Fact]
    public void Files_round_trip_and_name_their_snippet()
    {
        var snippet = DefaultSnippets.All.First(s => s.Name == "trantry");
        Assert.Equal(snippet, Snippet.Parse("trantry", snippet.ToFileText().Replace("\n", "\r\n"), snippet.Category));
        Assert.Equal(new Snippet("bare", "", "SELECT 1"), Snippet.Parse("bare", "SELECT 1\n"));
    }

    [Fact]
    public void Every_default_snippet_has_a_unique_name_a_description_and_one_cursor()
    {
        Assert.Equal(DefaultSnippets.All.Count, DefaultSnippets.All.Select(s => s.Name.ToLowerInvariant()).Distinct().Count());
        Assert.All(DefaultSnippets.All, s =>
        {
            Assert.NotEmpty(s.Description);
            Assert.Single(System.Text.RegularExpressions.Regex.Matches(s.Body, @"\$cursor\$"));
        });
    }
}
