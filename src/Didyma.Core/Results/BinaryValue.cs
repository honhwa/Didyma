using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Didyma.Core.Results;

/// <summary>What a binary cell holds, told by its first bytes, never by the column type.</summary>
public enum BinaryFormat
{
    Binary,
    Png,
    Jpeg,
    Gif,
    Bmp,
    Tiff,
    Icon,
    Pdf,
    Zip,
    Docx,
    Xlsx,
    Pptx,
    Gzip,
    Utf8Text,
    Utf16Text,
}

/// <summary>A binary cell for the cell viewer: its bytes from SSMS's "0x…" text, what they are, and whether SSMS cut them.</summary>
public static class BinaryValue
{
    internal const string HexDigits = "0123456789ABCDEF";
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly Encoding StrictUtf16 = new UnicodeEncoding(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true);
    private static readonly Encoding StrictUtf16BigEndian = new UnicodeEncoding(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: true);

    /// <summary>Whether SSMS shows a column of this type (as GetFormattedDataTypeName names it) as "0x…".</summary>
    public static bool IsBinaryType(string? sqlType) =>
        sqlType is not null && (sqlType.StartsWith("binary", StringComparison.OrdinalIgnoreCase)
            || sqlType.StartsWith("varbinary", StringComparison.OrdinalIgnoreCase)
            || sqlType.Equals("image", StringComparison.OrdinalIgnoreCase)
            || sqlType.Equals("timestamp", StringComparison.OrdinalIgnoreCase)
            || sqlType.Equals("rowversion", StringComparison.OrdinalIgnoreCase));

    /// <summary>The bytes of a "0x…" text; null when it is not one. An odd digit count gets a leading zero, as SQL Server reads 0xABC.</summary>
    public static byte[]? FromHex(string text)
    {
        if (text.Length < 2 || text[0] != '0' || (text[1] | 0x20) != 'x') return null;
        var digits = text.Length - 2;
        var odd = digits % 2;
        var bytes = new byte[(digits + 1) / 2];
        for (var i = 0; i < digits; i++)
        {
            var value = HexDigit(text[2 + i]);
            if (value < 0) return null;
            var position = i + odd;
            bytes[position / 2] |= (byte)(position % 2 == 0 ? value << 4 : value);
        }

        return bytes;
    }

    /// <summary>The "0x…" text SSMS shows for <paramref name="bytes"/>.</summary>
    public static string ToHex(byte[] bytes)
    {
        var text = new char[2 + bytes.Length * 2];
        text[0] = '0';
        text[1] = 'x';
        for (var i = 0; i < bytes.Length; i++)
        {
            text[2 + i * 2] = HexDigits[bytes[i] >> 4];
            text[3 + i * 2] = HexDigits[bytes[i] & 0xF];
        }

        return new string(text);
    }

    /// <summary>What <paramref name="bytes"/> hold, and their text when they are UTF-8 or UTF-16 text.</summary>
    public static (BinaryFormat Format, string? Text) Sniff(byte[] bytes)
    {
        if (StartsWith(bytes, 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A)) return (BinaryFormat.Png, null);
        if (StartsWith(bytes, 0xFF, 0xD8, 0xFF)) return (BinaryFormat.Jpeg, null);
        if (StartsWith(bytes, "GIF87a") || StartsWith(bytes, "GIF89a")) return (BinaryFormat.Gif, null);
        // "BM" alone is too common in text; a BMP header's reserved bytes 6..9 are zero.
        if (bytes.Length >= 26 && StartsWith(bytes, "BM") && bytes[6] == 0 && bytes[7] == 0 && bytes[8] == 0 && bytes[9] == 0) return (BinaryFormat.Bmp, null);
        if (StartsWith(bytes, 0x49, 0x49, 0x2A, 0x00) || StartsWith(bytes, 0x4D, 0x4D, 0x00, 0x2A)) return (BinaryFormat.Tiff, null);
        // An icon header plus at least one 16-byte entry, so a 4-byte integer 256 is not an icon.
        if (bytes.Length >= 22 && StartsWith(bytes, 0x00, 0x00, 0x01, 0x00) && (bytes[4] | bytes[5]) != 0) return (BinaryFormat.Icon, null);
        if (StartsWith(bytes, "%PDF-")) return (BinaryFormat.Pdf, null);
        if (StartsWith(bytes, 0x1F, 0x8B, 0x08)) return (BinaryFormat.Gzip, null);
        if (StartsWith(bytes, 0x50, 0x4B, 0x03, 0x04))
        {
            // Office files are ZIPs of known parts; entry names are stored uncompressed.
            var format = Contains(bytes, "word/document") ? BinaryFormat.Docx
                : Contains(bytes, "xl/workbook") ? BinaryFormat.Xlsx
                : Contains(bytes, "ppt/presentation") ? BinaryFormat.Pptx
                : BinaryFormat.Zip;
            return (format, null);
        }

        return DecodeText(bytes);
    }

    public static bool IsImage(BinaryFormat format) =>
        format is BinaryFormat.Png or BinaryFormat.Jpeg or BinaryFormat.Gif or BinaryFormat.Bmp or BinaryFormat.Tiff or BinaryFormat.Icon;

    public static string Extension(BinaryFormat format) => format switch
    {
        BinaryFormat.Png => "png",
        BinaryFormat.Jpeg => "jpg",
        BinaryFormat.Gif => "gif",
        BinaryFormat.Bmp => "bmp",
        BinaryFormat.Tiff => "tif",
        BinaryFormat.Icon => "ico",
        BinaryFormat.Pdf => "pdf",
        BinaryFormat.Zip => "zip",
        BinaryFormat.Docx => "docx",
        BinaryFormat.Xlsx => "xlsx",
        BinaryFormat.Pptx => "pptx",
        BinaryFormat.Gzip => "gz",
        BinaryFormat.Utf8Text or BinaryFormat.Utf16Text => "txt",
        _ => "bin",
    };

    public static string Describe(BinaryFormat format) => format switch
    {
        BinaryFormat.Png => "PNG image",
        BinaryFormat.Jpeg => "JPEG image",
        BinaryFormat.Gif => "GIF image",
        BinaryFormat.Bmp => "BMP image",
        BinaryFormat.Tiff => "TIFF image",
        BinaryFormat.Icon => "Icon",
        BinaryFormat.Pdf => "PDF document",
        BinaryFormat.Zip => "ZIP archive",
        BinaryFormat.Docx => "Word document",
        BinaryFormat.Xlsx => "Excel workbook",
        BinaryFormat.Pptx => "PowerPoint presentation",
        BinaryFormat.Gzip => "GZIP data",
        BinaryFormat.Utf8Text => "UTF-8 text",
        BinaryFormat.Utf16Text => "UTF-16 text",
        _ => "Binary",
    };

    /// <summary>
    /// Whether SSMS cut a value of <paramref name="length"/> characters or bytes. A grid keeps the first
    /// <paramref name="cap"/> of them (Results to Grid > Maximum Characters Retrieved) and a binary cell's
    /// "0x…" text shows half as many bytes. A value exactly that long cannot be told apart, so it counts as cut.
    /// </summary>
    public static bool IsCut(long length, int cap, bool fromHexText = false) => cap > 0 && length == (fromHexText ? cap / 2 : cap);

    private static (BinaryFormat, string?) DecodeText(byte[] bytes)
    {
        if (StartsWith(bytes, 0xEF, 0xBB, 0xBF)) return Text(BinaryFormat.Utf8Text, StrictUtf8, bytes, 3);
        if (StartsWith(bytes, 0xFF, 0xFE)) return Text(BinaryFormat.Utf16Text, StrictUtf16, bytes, 2);
        if (StartsWith(bytes, 0xFE, 0xFF)) return Text(BinaryFormat.Utf16Text, StrictUtf16BigEndian, bytes, 2);
        // Without a byte order mark, a few bytes are more likely a number or flags than text.
        if (bytes.Length < 4) return (BinaryFormat.Binary, null);
        var utf8 = Text(BinaryFormat.Utf8Text, StrictUtf8, bytes, 0);
        // shortcut: UTF-16 without a byte order mark must be mostly one script (Latin, Cyrillic, Greek…) to tell it from random bytes; CJK-only text stays binary, look at a sample if users store it.
        return utf8.Item2 is null && bytes.Length >= 8 && bytes.Length % 2 == 0 && MostlyOneHighByte(bytes) ? Text(BinaryFormat.Utf16Text, StrictUtf16, bytes, 0) : utf8;
    }

    private static (BinaryFormat, string?) Text(BinaryFormat format, Encoding encoding, byte[] bytes, int bom)
    {
        string text;
        try
        {
            text = encoding.GetString(bytes, bom, bytes.Length - bom);
        }
        catch (DecoderFallbackException)
        {
            return (BinaryFormat.Binary, null);
        }

        foreach (var c in text)
        {
            if (c is '\t' or '\r' or '\n') continue;
            if (CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.Control or UnicodeCategory.OtherNotAssigned or UnicodeCategory.PrivateUse) return (BinaryFormat.Binary, null);
        }

        return text.Length == 0 ? (BinaryFormat.Binary, null) : (format, text);
    }

    private static bool MostlyOneHighByte(byte[] bytes)
    {
        var counts = new int[256];
        var most = 0;
        for (var i = 1; i < bytes.Length; i += 2) most = Math.Max(most, ++counts[bytes[i]]);
        return most * 4 >= bytes.Length / 2 * 3;
    }

    private static int HexDigit(char c) =>
        c is >= '0' and <= '9' ? c - '0' : (c | 0x20) is >= 'a' and <= 'f' ? (c | 0x20) - 'a' + 10 : -1;

    private static bool StartsWith(byte[] bytes, params byte[] prefix)
    {
        if (bytes.Length < prefix.Length) return false;
        for (var i = 0; i < prefix.Length; i++)
        {
            if (bytes[i] != prefix[i]) return false;
        }

        return true;
    }

    private static bool StartsWith(byte[] bytes, string ascii) => StartsWith(bytes, Encoding.ASCII.GetBytes(ascii));

    private static bool Contains(byte[] bytes, string ascii)
    {
        var pattern = Encoding.ASCII.GetBytes(ascii);
        for (var i = Array.IndexOf(bytes, pattern[0]); i >= 0 && i <= bytes.Length - pattern.Length; i = Array.IndexOf(bytes, pattern[0], i + 1))
        {
            var k = 1;
            while (k < pattern.Length && bytes[i + k] == pattern[k]) k++;
            if (k == pattern.Length) return true;
        }

        return false;
    }
}

/// <summary>
/// A hex dump, "offset  16 bytes in hex  printable ASCII", made one line at a time as a list reads it,
/// so a virtualizing list shows megabytes without building them. Read-only.
/// </summary>
public sealed class HexDump : IReadOnlyList<string>, IList
{
    public const int BytesPerLine = 16;

    private readonly byte[] _bytes;

    public HexDump(byte[] bytes) => _bytes = bytes;

    public int Count => (_bytes.Length + BytesPerLine - 1) / BytesPerLine;

    public string this[int index]
    {
        get
        {
            if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
            var start = index * BytesPerLine;
            var count = Math.Min(BytesPerLine, _bytes.Length - start);
            var line = new StringBuilder(8 + 2 + BytesPerLine * 3 + 2 + BytesPerLine);
            line.Append(start.ToString("X8", CultureInfo.InvariantCulture)).Append("  ");
            for (var i = 0; i < BytesPerLine; i++)
            {
                if (i == BytesPerLine / 2) line.Append(' ');
                if (i < count) line.Append(BinaryValue.HexDigits[_bytes[start + i] >> 4]).Append(BinaryValue.HexDigits[_bytes[start + i] & 0xF]).Append(' ');
                else line.Append("   ");
            }

            line.Append(' ');
            for (var i = 0; i < count; i++)
            {
                var b = _bytes[start + i];
                line.Append(b is >= 0x20 and < 0x7F ? (char)b : '.');
            }

            return line.ToString();
        }
    }

    public IEnumerator<string> GetEnumerator()
    {
        for (var i = 0; i < Count; i++) yield return this[i];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    // Lines start with their own offset, so a line's index is read from it instead of searched for.
    int IList.IndexOf(object? value) =>
        value is string line && line.Length > 8 && int.TryParse(line.Substring(0, 8), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var offset)
            && offset % BytesPerLine == 0 && offset / BytesPerLine < Count && this[offset / BytesPerLine] == line
            ? offset / BytesPerLine
            : -1;

    bool IList.Contains(object? value) => ((IList)this).IndexOf(value) >= 0;

    object? IList.this[int index]
    {
        get => this[index];
        set => throw new NotSupportedException();
    }

    bool IList.IsReadOnly => true;
    bool IList.IsFixedSize => true;
    bool ICollection.IsSynchronized => false;
    object ICollection.SyncRoot => this;
    int IList.Add(object? value) => throw new NotSupportedException();
    void IList.Clear() => throw new NotSupportedException();
    void IList.Insert(int index, object? value) => throw new NotSupportedException();
    void IList.Remove(object? value) => throw new NotSupportedException();
    void IList.RemoveAt(int index) => throw new NotSupportedException();

    void ICollection.CopyTo(Array array, int index)
    {
        for (var i = 0; i < Count; i++) array.SetValue(this[i], index + i);
    }
}
