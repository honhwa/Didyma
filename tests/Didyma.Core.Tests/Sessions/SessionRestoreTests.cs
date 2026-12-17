using Didyma.Core.Sessions;
using Xunit;

namespace Didyma.Core.Tests.Sessions;

public class SessionRestoreTests
{
    private static SessionWindow Window(string server = "srv-test-01", string database = "Sales", string file = "") =>
        new("w1", "SQLQuery1.sql", file, server, database, true);

    private static readonly (string, string)[] Connections = { ("srv-dev-02", "Sales"), ("SRV-TEST-01", "master"), ("srv-test-01", "sales") };

    [Fact]
    public void Same_server_and_database_wins_then_same_server()
    {
        Assert.Equal(2, SessionRestore.Match(Window(), Connections));
        Assert.Equal(1, SessionRestore.Match(Window(database: "Inventory"), Connections));
    }

    [Fact]
    public void No_match_for_another_server_or_an_unconnected_window()
    {
        Assert.Equal(-1, SessionRestore.Match(Window(server: "srv-prod-09"), Connections));
        Assert.Equal(-1, SessionRestore.Match(Window(server: "", database: ""), Connections));
    }

    [Fact]
    public void An_unconnected_reopen_says_where_it_was_on_the_first_line()
    {
        Assert.Equal("-- srv-test-01/Sales\r\nselect 1", SessionRestore.Text(Window(), "select 1", connected: false));
        Assert.Equal("-- srv-test-01\r\nselect 1", SessionRestore.Text(Window(database: ""), "select 1", connected: false));
        Assert.Equal("select 1", SessionRestore.Text(Window(), "select 1", connected: true));
        Assert.Equal("select 1", SessionRestore.Text(Window(server: "", database: ""), "select 1", connected: false));
    }

    [Fact]
    public void A_copy_of_a_file_names_the_file()
    {
        Assert.Equal("-- srv-test-01/Sales\r\n-- Unsaved edits of C:\\Scripts\\report.sql\r\nselect 1",
            SessionRestore.Text(Window(file: @"C:\Scripts\report.sql"), "select 1", connected: false));
    }
}
