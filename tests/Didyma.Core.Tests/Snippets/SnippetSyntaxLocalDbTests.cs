using System;
using System.Linq;
using Didyma.Core.Snippets;
using Microsoft.Data.SqlClient;
using Xunit;
using Xunit.Abstractions;

namespace Didyma.Core.Tests.Snippets;

/// <summary>
/// The snippets that are whole statements must parse: SQL Server checks them with SET PARSEONLY
/// on LocalDB (syntax only, nothing runs). Returns early when LocalDB is not installed.
/// </summary>
public class SnippetSyntaxLocalDbTests
{
    private const string Server = @"Server=(localdb)\MSSQLLocalDB;Integrated Security=true;TrustServerCertificate=true;Encrypt=false;";
    private static readonly string[] Complete = { "numbers", "dates", "json", "stats", "xact", "errinfo", "begtran", "whileloop", "logspace" };
    private readonly ITestOutputHelper _output;

    public SnippetSyntaxLocalDbTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void Whole_statement_snippets_parse()
    {
        var snippets = DefaultSnippets.All
            .Where(s => s.Category.StartsWith("DBA", StringComparison.Ordinal) || s.Category == "Search the schema" || Complete.Contains(s.Name))
            .ToList();
        Assert.True(snippets.Count >= 20);

        using var connection = new SqlConnection(Server);
        try
        {
            connection.Open();
        }
        catch (Exception ex)
        {
            _output.WriteLine($"LocalDB not available, test not run: {ex.Message}");
            return;
        }

        using (var on = new SqlCommand("SET PARSEONLY ON;", connection)) on.ExecuteNonQuery();
        var failures = snippets
            .Select(s =>
            {
                try
                {
                    using var command = new SqlCommand(s.Render("", "\n").Text, connection);
                    command.ExecuteNonQuery();
                    return null;
                }
                catch (SqlException ex)
                {
                    return $"{s.Name}: {ex.Message}";
                }
            })
            .Where(f => f is not null)
            .ToList();

        Assert.Empty(failures);
    }
}
