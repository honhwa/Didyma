using System.Collections.Generic;
using System.Linq;
using Didyma.Core.Completion;
using Didyma.Core.Expansion;
using Didyma.Core.Snippets;
using Xunit;

namespace Didyma.Core.Tests.Snippets;

public class SnippetFieldTests
{
    [Fact]
    public void Fields_show_their_defaults_and_repeat_together()
    {
        var snippet = new Snippet("grp", "", "SELECT $column:Category$, COUNT(*)\nFROM $table:dbo.Orders$\nGROUP BY $column$;$cursor$");
        var r = snippet.RenderFields("", "\n");
        Assert.Equal("SELECT Category, COUNT(*)\nFROM dbo.Orders\nGROUP BY Category;", r.Text);
        Assert.Equal(r.Text.Length, r.Cursor);
        // Tab order: column (both places), then table.
        Assert.Equal(new[] { ("column", 7), ("column", 51), ("table", 31) }, r.Fields.Select(f => (f.Name, f.Start)));
        Assert.All(r.Fields, f => Assert.Equal(f.Name == "table" ? "dbo.Orders" : "Category", r.Text.Substring(f.Start, f.Length)));
    }

    [Fact]
    public void Variables_are_filled_in_and_unknown_names_become_fields()
    {
        var snippet = new Snippet("hdr", "", "-- $USER$ on $DATE$\nUSE $DB$;\nSELECT $what$");
        var r = snippet.RenderFields("", "\n", new Dictionary<string, string> { ["USER"] = "analyst", ["DATE"] = "2026-12-17", ["DB"] = "Sales" });
        Assert.Equal("-- analyst on 2026-12-17\nUSE Sales;\nSELECT what", r.Text);
        Assert.Equal("what", Assert.Single(r.Fields).Name);
    }

    [Fact]
    public void Money_and_json_paths_are_not_fields() =>
        Assert.Empty(new Snippet("j", "", "SELECT $5.00, '$.name', N'$x'").RenderFields("", "\n").Fields);

    [Fact]
    public void Tab_selects_the_first_field_and_knows_where_to_finish()
    {
        var snippets = new[] { new Snippet("cnt", "", "SELECT COUNT(*) FROM $table:dbo.Orders$ WHERE $cursor$") };
        const string text = "    cnt";
        var edit = TabExpander.TryExpand(text, text.Length, EmptyCatalog.Instance, null, snippets);
        Assert.NotNull(edit);
        var after = text.Remove(edit!.Start, edit.Length).Insert(edit.Start, edit.NewText);
        Assert.Equal("dbo.Orders", after.Substring(edit.SelectionStart, edit.SelectionLength));
        Assert.Equal(after.Length, edit.Finish);
        Assert.Equal("table", Assert.Single(edit.Fields!).Name);
    }
}
