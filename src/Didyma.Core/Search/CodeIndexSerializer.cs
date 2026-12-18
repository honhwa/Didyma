using System;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Didyma.Core.Search;

/// <summary>
/// A compact, GZip-compressed binary form of a <see cref="CodeIndex"/> for the disk cache (code text
/// compresses well). A file from an older or unrecognised format, or anything corrupt, reads as null
/// and the database is simply indexed again.
/// </summary>
public static class CodeIndexSerializer
{
    private const string Magic = "DIDYCODE";
    public const int FormatVersion = 1;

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

            var database = r.ReadString();
            var refreshedUtc = DateTime.FromBinary(r.ReadInt64());
            var objects = new CodeObject[r.ReadInt32()];
            for (var i = 0; i < objects.Length; i++)
            {
                var objectId = r.ReadInt32();
                var db = r.ReadString();
                var schema = r.ReadString();
                var name = r.ReadString();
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

    private static string? ReadOptional(BinaryReader r) => r.ReadBoolean() ? r.ReadString() : null;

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
