using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Didyma.Core.Search;
using Xunit;

namespace Didyma.Core.Tests.Search;

public class CodeIndexSerializerTests
{
    [Fact]
    public void A_code_index_round_trips_including_null_definitions_and_unicode()
    {
        var modified = new DateTime(2026, 6, 1, 12, 30, 0, DateTimeKind.Utc);
        var original = new CodeIndex("AeroOps", new[]
        {
            new CodeObject(101, "AeroOps", "ops", "GetFlightLegs", CodeKind.Procedure, null,
                "CREATE PROCEDURE ops.GetFlightLegs AS SELECT * FROM ops.FlightLeg; -- → ✓ done", modified),
            new CodeObject(102, "AeroOps", "crm", "GetBookings", CodeKind.Procedure, null, null, modified), // encrypted: no definition
            new CodeObject(500103, "AeroOps", "ops", "TotalMinutes", CodeKind.ComputedColumn, "FlightLeg",
                "DATEDIFF(MINUTE, DepartureUtc, ArrivalUtc)", modified),
            new CodeObject(777, "", "", "Archive old bookings", CodeKind.JobStep, "NightlyArchive",
                "EXEC dbo.ArchiveOldBookings;", modified),
        }, modified, CodeIndexSerializer.FormatVersion);

        using var stream = new MemoryStream();
        CodeIndexSerializer.Write(stream, original);
        stream.Position = 0;
        var copy = CodeIndexSerializer.Read(stream)!;

        Assert.NotNull(copy);
        Assert.Equal(original.Database, copy.Database);
        Assert.Equal(original.RefreshedUtc, copy.RefreshedUtc);
        Assert.Equal(original.FormatVersion, copy.FormatVersion);
        Assert.Equal(original.Objects, copy.Objects);
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 1, 2, 3, 4 })]
    [InlineData(new byte[] { 0x1f, 0x8b, 0x08, 0x00 })]
    public void Corrupt_streams_read_as_null(byte[] bytes) => Assert.Null(CodeIndexSerializer.Read(new MemoryStream(bytes)));

    [Fact]
    public void Wrong_magic_reads_as_null()
    {
        using var raw = new MemoryStream();
        using (var gzip = new GZipStream(raw, CompressionMode.Compress, leaveOpen: true))
        using (var w = new BinaryWriter(gzip))
        {
            w.Write(Encoding.ASCII.GetBytes("WRONGMAG"));
            w.Write(CodeIndexSerializer.FormatVersion);
        }

        raw.Position = 0;
        Assert.Null(CodeIndexSerializer.Read(raw));
    }

    [Fact]
    public void Older_format_version_reads_as_null()
    {
        using var raw = new MemoryStream();
        using (var gzip = new GZipStream(raw, CompressionMode.Compress, leaveOpen: true))
        using (var w = new BinaryWriter(gzip))
        {
            w.Write(Encoding.ASCII.GetBytes("DIDYCODE"));
            w.Write(CodeIndexSerializer.FormatVersion - 1);
        }

        raw.Position = 0;
        Assert.Null(CodeIndexSerializer.Read(raw));
    }

    [Fact]
    public void An_implausible_object_count_reads_as_null()
    {
        using var raw = new MemoryStream();
        using (var gzip = new GZipStream(raw, CompressionMode.Compress, leaveOpen: true))
        using (var w = new BinaryWriter(gzip))
        {
            w.Write(Encoding.ASCII.GetBytes("DIDYCODE"));
            w.Write(CodeIndexSerializer.FormatVersion);
            w.Write("AeroOps");
            w.Write(DateTime.UtcNow.ToBinary());
            w.Write(int.MaxValue); // claims ~2.1 billion objects
        }

        raw.Position = 0;
        Assert.Null(CodeIndexSerializer.Read(raw));
    }

    [Fact]
    public void An_implausible_string_length_reads_as_null()
    {
        using var raw = new MemoryStream();
        using (var gzip = new GZipStream(raw, CompressionMode.Compress, leaveOpen: true))
        using (var w = new BinaryWriter(gzip))
        {
            w.Write(Encoding.ASCII.GetBytes("DIDYCODE"));
            w.Write(CodeIndexSerializer.FormatVersion);
            w.Write7BitEncodedInt(200_000_000); // claims a 200 MB database name, past the 64 MB cap; no bytes follow
        }

        raw.Position = 0;
        Assert.Null(CodeIndexSerializer.Read(raw));
    }

    [Fact]
    public void File_names_are_safe_case_insensitive_and_distinct_per_database()
    {
        Assert.Equal(CodeIndexSerializer.FileNameFor(@"SRV\INST", "AeroOps"), CodeIndexSerializer.FileNameFor(@"srv\inst", "aeroops"));
        Assert.NotEqual(CodeIndexSerializer.FileNameFor(@"SRV\INST", "AeroOps"), CodeIndexSerializer.FileNameFor(@"SRV\INST", "AeroOpsArchive"));
        Assert.Matches("^[0-9a-f]+$", CodeIndexSerializer.FileNameFor(@"SRV\INST é", "AeroOps"));
    }
}
