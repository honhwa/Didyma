using System.Linq;
using Didyma.Core.Assistant;
using Xunit;

namespace Didyma.Core.Tests.Assistant;

public class ChatMarkdownTests
{
    [Fact]
    public void Paragraphs_keep_their_line_breaks_and_split_at_blank_lines()
    {
        var blocks = ChatMarkdown.Parse("I found ops.FlightLeg.\nIt has 5 columns.\r\n\r\nShall I run it?");

        Assert.Equal(new[] { "I found ops.FlightLeg.\nIt has 5 columns.", "Shall I run it?" }, blocks.Select(b => b.Text));
        Assert.All(blocks, b => Assert.Equal(MarkdownBlockKind.Paragraph, b.Kind));
    }

    [Fact]
    public void Bullets_and_numbered_items_are_items()
    {
        var blocks = ChatMarkdown.Parse("Candidates:\n- AeroOps\n* AeroOpsArchive\n1. ops.FlightLeg\n2) crm.Booking\n  with its passengers");

        Assert.Equal(new[] { MarkdownBlockKind.Paragraph, MarkdownBlockKind.Bullet, MarkdownBlockKind.Bullet, MarkdownBlockKind.Numbered, MarkdownBlockKind.Numbered }, blocks.Select(b => b.Kind));
        Assert.Equal("AeroOps", blocks[1].Text);
        Assert.Equal(2, blocks[4].Number);
        Assert.Equal("crm.Booking\nwith its passengers", blocks[4].Text);
    }

    [Fact]
    public void A_fenced_block_keeps_its_text_as_written_even_while_it_streams()
    {
        var closed = ChatMarkdown.Parse("Here:\n```sql\nSELECT *\n  FROM ops.FlightLeg;\n```\nDone.");
        var open = ChatMarkdown.Parse("Here:\n```sql\nSELECT *");

        Assert.Equal(new[] { MarkdownBlockKind.Paragraph, MarkdownBlockKind.Code, MarkdownBlockKind.Paragraph }, closed.Select(b => b.Kind));
        Assert.Equal("SELECT *\n  FROM ops.FlightLeg;", closed[1].Text);
        Assert.Equal("SELECT *", open[1].Text);
    }

    [Fact]
    public void Inlines_mark_bold_and_code()
    {
        var spans = ChatMarkdown.Inlines("Use **AeroOps** and `ops.FlightLeg`, not **unclosed");

        Assert.Equal(new[] { ("Use ", false, false), ("AeroOps", true, false), (" and ", false, false), ("ops.FlightLeg", false, true), (", not **unclosed", false, false) },
            spans.Select(s => (s.Text, s.Bold, s.Code)));
    }

    [Fact]
    public void A_heading_reads_as_a_bold_paragraph()
    {
        var block = Assert.Single(ChatMarkdown.Parse("## Today's departures"));

        Assert.Equal("**Today's departures**", block.Text);
    }
}
