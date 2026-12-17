using System.Collections;
using System.Linq;
using System.Text;
using Didyma.Core.Results;
using Xunit;

namespace Didyma.Core.Tests.Results;

public sealed class BinaryValueTests
{
    [Theory]
    [InlineData("0x0A1b", new byte[] { 0x0A, 0x1B })]
    [InlineData("0XFF", new byte[] { 0xFF })]
    [InlineData("0xABC", new byte[] { 0x0A, 0xBC })]
    [InlineData("0x1", new byte[] { 0x01 })]
    [InlineData("0x", new byte[0])]
    public void Hex_text_becomes_bytes(string text, byte[] expected)
    {
        Assert.Equal(expected, BinaryValue.FromHex(text));
    }

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("0xZZ")]
    [InlineData("0x12 34")]
    [InlineData("1x12")]
    [InlineData("NULL")]
    public void Anything_else_is_not_hex(string text)
    {
        Assert.Null(BinaryValue.FromHex(text));
    }

    [Fact]
    public void Bytes_become_hex_text_as_ssms_writes_it()
    {
        Assert.Equal("0x", BinaryValue.ToHex(new byte[0]));
        Assert.Equal("0x00AB7FFF", BinaryValue.ToHex(new byte[] { 0x00, 0xAB, 0x7F, 0xFF }));
        var all = Enumerable.Range(0, 256).Select(b => (byte)b).ToArray();
        Assert.Equal(all, BinaryValue.FromHex(BinaryValue.ToHex(all)));
    }

    [Theory]
    [InlineData("varbinary(max)", true)]
    [InlineData("binary(16)", true)]
    [InlineData("image", true)]
    [InlineData("timestamp", true)]
    [InlineData("varchar(10)", false)]
    [InlineData("nvarchar(max)", false)]
    [InlineData(null, false)]
    public void Binary_types_are_known(string? type, bool binary)
    {
        Assert.Equal(binary, BinaryValue.IsBinaryType(type));
    }

    [Theory]
    [InlineData("89504E470D0A1A0A0000000D49484452", BinaryFormat.Png)]
    [InlineData("FFD8FFE000104A464946", BinaryFormat.Jpeg)]
    [InlineData("474946383961010001", BinaryFormat.Gif)]
    [InlineData("424D3A0000000000000036000000280000000100000001000100180000000000", BinaryFormat.Bmp)]
    [InlineData("49492A0008000000", BinaryFormat.Tiff)]
    [InlineData("4D4D002A00000008", BinaryFormat.Tiff)]
    [InlineData("00000100010010100000010020006804000016000000", BinaryFormat.Icon)]
    [InlineData("255044462D312E370A", BinaryFormat.Pdf)]
    [InlineData("1F8B0800000000000000", BinaryFormat.Gzip)]
    [InlineData("504B030414000000080000000000", BinaryFormat.Zip)]
    [InlineData("00000100", BinaryFormat.Binary)]
    [InlineData("00000000000007D1", BinaryFormat.Binary)]
    [InlineData("8F3AD1C2E5F70B9A4C1D2E3F405162738495A6B7C8D9EAFB0C1D2E3F40516273", BinaryFormat.Binary)]
    [InlineData("", BinaryFormat.Binary)]
    public void Formats_are_told_by_their_first_bytes(string hex, BinaryFormat expected)
    {
        Assert.Equal(expected, BinaryValue.Sniff(BinaryValue.FromHex("0x" + hex)!).Format);
    }

    [Theory]
    [InlineData("word/document.xml", BinaryFormat.Docx)]
    [InlineData("xl/workbook.xml", BinaryFormat.Xlsx)]
    [InlineData("ppt/presentation.xml", BinaryFormat.Pptx)]
    public void Office_files_are_named_by_their_parts(string part, BinaryFormat expected)
    {
        var zip = new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x14, 0x00 }.Concat(Encoding.ASCII.GetBytes("[Content_Types].xml...." + part + "...")).ToArray();

        Assert.Equal(expected, BinaryValue.Sniff(zip).Format);
    }

    [Fact]
    public void Bm_text_is_not_a_bitmap()
    {
        const string text = "BMW and other cars, all of them fast";
        Assert.Equal((BinaryFormat.Utf8Text, text), BinaryValue.Sniff(Encoding.UTF8.GetBytes(text)));
    }

    [Theory]
    [InlineData("Café ☕\r\n\tdone")]
    [InlineData("{\"id\": 1}")]
    public void Utf8_text_is_decoded(string text)
    {
        Assert.Equal((BinaryFormat.Utf8Text, text), BinaryValue.Sniff(Encoding.UTF8.GetBytes(text)));
        Assert.Equal((BinaryFormat.Utf8Text, text), BinaryValue.Sniff(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(text)).ToArray()));
    }

    [Theory]
    [InlineData("Merhaba dünya, Şişli")]
    [InlineData("Привет, мир")]
    [InlineData("Abcd")]
    public void Utf16_text_is_decoded(string text)
    {
        Assert.Equal((BinaryFormat.Utf16Text, text), BinaryValue.Sniff(Encoding.Unicode.GetBytes(text)));
        Assert.Equal((BinaryFormat.Utf16Text, text), BinaryValue.Sniff(Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(text)).ToArray()));
        Assert.Equal((BinaryFormat.Utf16Text, text), BinaryValue.Sniff(Encoding.BigEndianUnicode.GetPreamble().Concat(Encoding.BigEndianUnicode.GetBytes(text)).ToArray()));
    }

    [Theory]
    [InlineData("0102")]
    [InlineData("4D5A")]
    [InlineData("414243")]
    [InlineData("410042006300")]
    public void A_few_bytes_without_a_byte_order_mark_stay_binary(string hex)
    {
        Assert.Equal((BinaryFormat.Binary, null), BinaryValue.Sniff(BinaryValue.FromHex("0x" + hex)!));
    }

    [Fact]
    public void Invalid_or_control_heavy_bytes_are_not_text()
    {
        Assert.Equal((BinaryFormat.Binary, null), BinaryValue.Sniff(new byte[] { 0xC3, 0x28, 0x41 }));
        Assert.Equal((BinaryFormat.Binary, null), BinaryValue.Sniff(new byte[] { 0x41, 0x00, 0x01, 0x42 }));
        Assert.Equal((BinaryFormat.Binary, null), BinaryValue.Sniff(new byte[] { 0xEF, 0xBB, 0xBF }));
    }

    [Theory]
    [InlineData(BinaryFormat.Png, "png")]
    [InlineData(BinaryFormat.Jpeg, "jpg")]
    [InlineData(BinaryFormat.Pdf, "pdf")]
    [InlineData(BinaryFormat.Docx, "docx")]
    [InlineData(BinaryFormat.Gzip, "gz")]
    [InlineData(BinaryFormat.Utf16Text, "txt")]
    [InlineData(BinaryFormat.Binary, "bin")]
    public void Each_format_saves_with_its_extension(BinaryFormat format, string extension)
    {
        Assert.Equal(extension, BinaryValue.Extension(format));
    }

    [Theory]
    [InlineData(65_535, 65_535, false, true)]
    [InlineData(40_000, 65_535, false, false)]
    [InlineData(8_000, 1_000, false, false)]
    [InlineData(32_767, 65_535, true, true)]
    [InlineData(32_766, 65_535, true, false)]
    [InlineData(10, 0, false, false)]
    public void A_value_as_long_as_the_cap_was_cut(long length, int cap, bool fromHexText, bool cut)
    {
        Assert.Equal(cut, BinaryValue.IsCut(length, cap, fromHexText));
    }

    [Fact]
    public void Hex_dump_lines_show_offset_bytes_and_ascii()
    {
        var dump = new HexDump(Encoding.ASCII.GetBytes("0123456789ABCDEFGH").Concat(new byte[] { 0x00, 0x7F }).ToArray());

        Assert.Equal(2, dump.Count);
        Assert.Equal("00000000  30 31 32 33 34 35 36 37  38 39 41 42 43 44 45 46  0123456789ABCDEF", dump[0]);
        Assert.Equal("00000010  47 48 00 7F " + new string(' ', 12) + " " + new string(' ', 24) + " GH..", dump[1]);
        Assert.Equal(new[] { dump[0], dump[1] }, dump.ToArray());
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(16, 1)]
    [InlineData(17, 2)]
    [InlineData(10_485_760, 655_360)]
    public void Hex_dump_has_a_line_per_16_bytes(int length, int lines)
    {
        Assert.Equal(lines, new HexDump(new byte[length]).Count);
    }

    [Fact]
    public void Hex_dump_finds_a_line_by_its_offset_for_a_virtualizing_list()
    {
        IList dump = new HexDump(new byte[100]);

        Assert.Equal(3, dump.IndexOf(dump[3]));
        Assert.Equal(-1, dump.IndexOf("00000030  not this line"));
        Assert.Equal(-1, dump.IndexOf("zzzzzzzz"));
        Assert.Equal(-1, dump.IndexOf(42));
        Assert.True(dump.IsReadOnly);
    }
}
