using System;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Didyma.Core.Search;

/// <summary>
/// A compact, GZip-compressed binary form of a <see cref="CodeIndex"/> for the disk cache (code text
/// compresses well). A file from an older or unrecognised format, or anything corrupt, reads as null
/// and the database is simply indexed again. Object counts and string lengths read from the file are
/// capped, so a corrupt or hostile file cannot make <see cref="Read"/> allocate without bound.
/// </summary>
public static class CodeIndexSerializer
{
    private const string Magic = "DIDYCODE";
    public const int FormatVersion = 2;

    private const int MaxObjectCount = 5_000_000;
    private const int MaxStringBytes = 64 * 1024 * 1024;

    public static void Write(Stream stream, CodeIndex index)
    {
        using var gzip = new GZipStream(stream, CompressionMode.Compress, leaveOpen: true);
        using var w = new BinaryWriter(gzip, Encoding.UTF8, leaveOpen: true);
        w.Write(Encoding.ASCII.GetBytes(Magic));
        w.Write(FormatVersion);
        w.Write(index.Database);
        w.Write(index.RefreshedUtc.ToBinary());
        w.Write(index.Objects.Count);
        foreach (var o in index.Objects)
        {
            w.Write(o.ObjectId);
            w.Write(o.Database);
            w.Write(o.Schema);
            w.Write(o.Name);
            w.Write((byte)o.Kind);
            WriteOptional(w, o.Parent);
            WriteOptional(w, o.Definition);
            w.Write(o.Modified.ToBinary());
        }
    }

    /// <summary>Null when the stream is not a code index of the current format, or anything in it could not be read.</summary>
    public static CodeIndex? Read(Stream stream)
    {
        try
        {
            using var gzip = new GZipStream(stream, CompressionMode.Decompress, leaveOpen: true);
            using var r = new BinaryReader(gzip, Encoding.UTF8, leaveOpen: true);
            var magic = r.ReadBytes(Magic.Length);
            if (magic.Length != Magic.Length || Encoding.ASCII.GetString(magic) != Magic) return null;
            if (r.ReadInt32() != FormatVersion) return null;

            var database = ReadBoundedString(r);
            var refreshedUtc = DateTime.FromBinary(r.ReadInt64());
            var count = r.ReadInt32();
            if (count < 0 || count > MaxObjectCount) return null;
            var objects = new CodeObject[count];
            for (var i = 0; i < objects.Length; i++)
            {
                var objectId = r.ReadInt64();
                var db = ReadBoundedString(r);
                var schema = ReadBoundedString(r);
                var name = ReadBoundedString(r);
                var kind = (CodeKind)r.ReadByte();
                var parent = ReadOptional(r);
                var definition = ReadOptional(r);
                var modified = DateTime.FromBinary(r.ReadInt64());
                objects[i] = new CodeObject(objectId, db, schema, name, kind, parent, definition, modified);
            }

            return new CodeIndex(database, objects, refreshedUtc, FormatVersion);
        }
        catch (Exception ex) when (ex is EndOfStreamException or IOException or InvalidDataException or ArgumentException or ObjectDisposedException)
        {
            return null;
        }
    }

    private static void WriteOptional(BinaryWriter w, string? text)
    {
        w.Write(text is not null);
        if (text is not null) w.Write(text);
    }

    private static string? ReadOptional(BinaryReader r) => r.ReadBoolean() ? ReadBoundedString(r) : null;

    /// <summary>
    /// Reads a string in the same length-prefixed form as <see cref="BinaryWriter.Write(string)"/>, but
    /// rejects an implausible length up front instead of letting a corrupt file's length prefix drive
    /// an unbounded allocation.
    /// </summary>
    private static string ReadBoundedString(BinaryReader r)
    {
        var length = Read7BitEncodedInt(r);
        if (length < 0 || length > MaxStringBytes) throw new InvalidDataException("String length out of range.");
        var bytes = r.ReadBytes(length);
        if (bytes.Length != length) throw new EndOfStreamException();
        return Encoding.UTF8.GetString(bytes);
    }

    private static int Read7BitEncodedInt(BinaryReader r)
    {
        var result = 0;
        var shift = 0;
        byte b;
        do
        {
            if (shift >= 35) throw new InvalidDataException("Invalid 7-bit encoded length.");
            b = r.ReadByte();
            result |= (b & 0x7F) << shift;
            shift += 7;
        } while ((b & 0x80) != 0);

        return result;
    }

    /// <summary>A safe, case-insensitive file name for one server and database: hex SHA-256 of both.</summary>
    public static string FileNameFor(string serverKey, string database)
    {
        using var sha = SHA256.Create();
        var bytes = Encoding.UTF8.GetBytes(serverKey.ToUpperInvariant() + "|" + database.ToUpperInvariant());
        var hash = sha.ComputeHash(bytes);
        var sb = new StringBuilder(hash.Length * 2);
        foreach (var b in hash) sb.Append(b.ToString("x2"));
        return sb.ToString();
    }
}
