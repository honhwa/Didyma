using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Didyma.Core.Catalog;

/// <summary>
/// A compact binary form of a <see cref="DatabaseCatalog"/> for the disk cache, so a new SSMS
/// session completes at once from what the last one loaded while the server is re-read in the
/// background. A file in an older format reads as null and is simply loaded again.
/// </summary>
public static class CatalogSerializer
{
    private const int Format = 3;

    public static void Write(Stream stream, DatabaseCatalog catalog)
    {
        using var w = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        w.Write(Format);
        w.Write(catalog.Name);
        w.Write(catalog.Objects.Count);
        foreach (var o in catalog.Objects)
        {
            w.Write(o.Schema);
            w.Write(o.Name);
            w.Write((byte)o.Kind);
            w.Write(o.RowCount ?? -1);
            WriteOptional(w, o.Owner);
            WriteOptional(w, o.Description);
            w.Write(o.Columns.Count);
            foreach (var c in o.Columns)
            {
                w.Write(c.Name);
                w.Write(c.Type);
                w.Write((byte)((c.Nullable ? 1 : 0) | (c.Identity ? 2 : 0) | (c.PrimaryKey ? 4 : 0) | (c.Insertable ? 8 : 0)));
                WriteOptional(w, c.Description);
                w.Write(c.Classification is not null);
                if (c.Classification is { } classification)
                {
                    WriteOptional(w, classification.Label);
                    WriteOptional(w, classification.InformationType);
                    w.Write(classification.Rank ?? -1);
                }
            }

            w.Write(o.Parameters?.Count ?? -1);
            foreach (var p in o.Parameters ?? Array.Empty<ParameterInfo>())
            {
                w.Write(p.Name);
                w.Write(p.Type);
                w.Write(p.Output);
                WriteOptional(w, p.Description);
            }
        }

        w.Write(catalog.ForeignKeys.Count);
        foreach (var fk in catalog.ForeignKeys)
        {
            w.Write(fk.FromSchema);
            w.Write(fk.FromTable);
            w.Write(fk.ToSchema);
            w.Write(fk.ToTable);
            w.Write(fk.Columns.Count);
            foreach (var pair in fk.Columns)
            {
                w.Write(pair.From);
                w.Write(pair.To);
            }
        }
    }

    /// <summary>Null when the stream is not a catalog of the current format.</summary>
    public static DatabaseCatalog? Read(Stream stream)
    {
        try
        {
            using var r = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
            if (r.ReadInt32() != Format) return null;
            var name = r.ReadString();
            var objects = new DbObject[r.ReadInt32()];
            for (var i = 0; i < objects.Length; i++)
            {
                var schema = r.ReadString();
                var objectName = r.ReadString();
                var kind = (ObjectKind)r.ReadByte();
                var rows = r.ReadInt64();
                var owner = ReadOptional(r) is { } ownerName ? string.Intern(ownerName) : null;
                var description = ReadOptional(r);
                var columns = new ColumnInfo[r.ReadInt32()];
                for (var c = 0; c < columns.Length; c++)
                {
                    var columnName = r.ReadString();
                    var type = r.ReadString();
                    var flags = r.ReadByte();
                    var columnDescription = ReadOptional(r);
                    var classification = r.ReadBoolean() ? new Classification(ReadOptional(r), ReadOptional(r), r.ReadInt32() is var rank and >= 0 ? rank : null) : null;
                    columns[c] = new ColumnInfo(columnName, type, (flags & 1) != 0, (flags & 2) != 0, (flags & 4) != 0, (flags & 8) != 0, columnDescription, classification);
                }

                var parameterCount = r.ReadInt32();
                var parameters = parameterCount < 0 ? null : new ParameterInfo[parameterCount];
                for (var p = 0; p < parameterCount; p++)
                {
                    parameters![p] = new ParameterInfo(r.ReadString(), r.ReadString(), r.ReadBoolean(), ReadOptional(r));
                }

                objects[i] = new DbObject(schema, objectName, kind, columns, rows < 0 ? null : rows, parameters, owner, description);
            }

            var foreignKeys = new List<ForeignKey>();
            for (var count = r.ReadInt32(); count > 0; count--)
            {
                var fromSchema = r.ReadString();
                var fromTable = r.ReadString();
                var toSchema = r.ReadString();
                var toTable = r.ReadString();
                var pairs = new KeyColumnPair[r.ReadInt32()];
                for (var p = 0; p < pairs.Length; p++)
                {
                    pairs[p] = new KeyColumnPair(r.ReadString(), r.ReadString());
                }

                foreignKeys.Add(new ForeignKey(fromSchema, fromTable, toSchema, toTable, pairs));
            }

            return new DatabaseCatalog(name, objects, foreignKeys);
        }
        catch (Exception ex) when (ex is EndOfStreamException or IOException or InvalidCastException or ArgumentException)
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

    /// <summary>A file name for any database or server name: hex of its UTF-8 bytes, case-folded.</summary>
    public static string FileNameFor(string name)
    {
        var bytes = Encoding.UTF8.GetBytes(name.ToUpperInvariant());
        var sb = new StringBuilder(bytes.Length * 2);
        foreach (var b in bytes) sb.Append(b.ToString("x2"));
        return sb.ToString();
    }
}
