using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Didyma.Core.Assistant;
using Didyma.Core.Catalog;
using Xunit;

namespace Didyma.Core.Tests.Assistant;

public class SchemaSearchTests
{
    private static readonly IReadOnlyList<DatabaseCatalog> Catalogs = FakeHost.Catalogs;

    [Fact]
    public void Initials_find_the_archive_database() =>
        Assert.Equal("AeroOpsArchive", (string)SchemaSearch.Find(Catalogs, "AOA", null)[0]["database"]!);

    [Theory]
    [InlineData("FL")]
    [InlineData("flight leg")]
    [InlineData("flightleg")]
    public void Spoken_or_typed_shorthand_finds_the_table(string text) =>
        Assert.Equal("AeroOps.ops.FlightLeg", (string)SchemaSearch.Find(Catalogs, text, "table")[0]["name"]!);

    [Theory]
    [InlineData("arrow ops archive", null)]
    [InlineData("arrow ops archive", "database")]
    [InlineData("Aero Ops Archiv", null)]
    [InlineData("airo ops arşiv", null)]
    public void A_name_garbled_by_speech_still_finds_the_database(string text, string? kind) =>
        Assert.Equal("AeroOpsArchive", (string)SchemaSearch.Find(Catalogs, text, kind)[0]["name"]!);

    [Fact]
    public void A_similar_name_says_so()
    {
        var hits = SchemaSearch.Find(Catalogs, "arrow ops archive", null);

        Assert.Equal("similar", (string)hits[0]["match"]!);
        Assert.Equal("AeroOps", (string)hits[1]["name"]!); // the next best, still offered
    }

    [Theory]
    [InlineData("flight legs", "AeroOps.ops.FlightLeg")]
    [InlineData("flayt leg", "AeroOps.ops.FlightLeg")]
    [InlineData("the passengers", "AeroOps.crm.Passenger")]
    [InlineData("air kraft", "AeroOps.fleet.Aircraft")]
    public void Spoken_words_close_to_a_table_name_find_it_first(string text, string expected) =>
        Assert.Equal(expected, (string)SchemaSearch.Find(Catalogs, text, "table")[0]["name"]!);

    [Fact]
    public void Structural_matches_stay_ahead_of_similar_names()
    {
        var hits = SchemaSearch.Find(Catalogs, "AOA", null);

        Assert.Equal("initials", (string)hits[0]["match"]!);
        Assert.Equal("AeroOpsArchive", (string)hits[0]["name"]!);
    }

    [Fact]
    public void Overview_names_the_databases_and_the_current_databases_tables()
    {
        var text = SchemaSearch.Overview(Catalogs, "AeroOps");

        Assert.Contains("Databases on this server: AeroOps, AeroOpsArchive.", text);
        Assert.Contains("database is AeroOps", text);
        Assert.Contains("crm.Passenger, fleet.Aircraft, ops.FlightLeg", text);
    }

    [Fact]
    public void Overview_of_a_large_database_gives_its_schemas_and_a_count_instead_of_every_table()
    {
        var objects = Enumerable.Range(0, 301).Select(i => new DbObject(i % 2 == 0 ? "ops" : "crm", "Table" + i, ObjectKind.Table, Array.Empty<ColumnInfo>())).ToList();
        var catalogs = new[] { new DatabaseCatalog("AeroOps", objects, Array.Empty<ForeignKey>()), new DatabaseCatalog("AeroOpsArchive", Array.Empty<DbObject>(), Array.Empty<ForeignKey>()) };

        var text = SchemaSearch.Overview(catalogs, "AeroOps");

        Assert.Contains("301 tables and views in the schemas crm, ops", text);
        Assert.DoesNotContain("Table1", text);
    }

    [Fact]
    public void Kind_filters_and_results_name_the_match()
    {
        var hits = SchemaSearch.Find(Catalogs, "AOA", "database");
        Assert.All(hits, h => Assert.Equal("database", (string)h["kind"]!));
        Assert.Equal("initials", (string)hits[0]["match"]!);
    }

    [Fact]
    public void Describe_caps_columns()
    {
        var columns = Enumerable.Range(1, 600).Select(i => new ColumnInfo("Column" + i, "INT", true, false, false)).ToList();
        var wide = new DbObject("ops", "WideLeg", ObjectKind.Table, columns);
        var catalog = new DatabaseCatalog("AeroOps", new[] { wide }, Array.Empty<ForeignKey>());

        var json = SchemaSearch.Describe(catalog, wide);

        Assert.Equal(300, json["columns"]!.Count());
        Assert.Equal(300, (int)json["moreColumns"]!);
    }

    [Fact]
    public void Describe_lists_classification_and_foreign_keys()
    {
        var booking = new DbObject("crm", "Booking", ObjectKind.Table, new[] { new ColumnInfo("BookingId", "INT", false, true, true), new ColumnInfo("PassengerId", "INT", false, false, false) });
        var passenger = Catalogs[0].Find("crm", "Passenger")!;
        var catalog = new DatabaseCatalog("AeroOps", new[] { booking, passenger },
            new[] { new ForeignKey("crm", "Booking", "crm", "Passenger", new[] { new KeyColumnPair("PassengerId", "PassengerId") }) });

        var json = SchemaSearch.Describe(catalog, passenger);

        Assert.Equal("Confidential · Name · rank High", (string)json["columns"]![1]!["classification"]!);
        Assert.Equal("crm.Booking (PassengerId) -> crm.Passenger (PassengerId)", (string)json["foreignKeys"]![0]!);
    }

    [Fact]
    public void Find_is_fast_on_two_thousand_tables()
    {
        var words = new[] { "Flight", "Leg", "Booking", "Passenger", "Aircraft", "Crew", "Gate", "Fare", "Route", "Delay" };
        var objects = Enumerable.Range(0, 2000)
            .Select(i => new DbObject("ops", words[i % 10] + words[i / 10 % 10] + words[i / 100 % 10] + i, ObjectKind.Table, Array.Empty<ColumnInfo>()))
            .ToList();
        var catalogs = new[] { new DatabaseCatalog("AeroOps", objects, Array.Empty<ForeignKey>()) };
        SchemaSearch.Find(catalogs, "flight leg", "table"); // JIT warm-up

        var watch = Stopwatch.StartNew();
        var hits = SchemaSearch.Find(catalogs, "flight leg", "table");
        watch.Stop();

        Assert.Equal(10, hits.Count);
        Assert.True(watch.ElapsedMilliseconds < 50, $"took {watch.ElapsedMilliseconds} ms");
    }
}
