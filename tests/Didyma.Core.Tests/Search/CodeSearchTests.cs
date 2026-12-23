using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using Didyma.Core.Search;
using Xunit;

namespace Didyma.Core.Tests.Search;

public class CodeSearchTests
{
    private static readonly DateTime Modified = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static SearchQuery Query(
        string text,
        PatternMode mode = PatternMode.Plain,
        bool wholeWord = false,
        MatchOn matchOn = MatchOn.Both,
        IReadOnlyCollection<CodeKind>? kinds = null,
        IReadOnlyCollection<string>? databases = null,
        int perDatabaseLimit = 0) =>
        new SearchQuery(text, mode, wholeWord, matchOn, kinds, databases, perDatabaseLimit);

    private static SearchResult Find(IEnumerable<CodeIndex> indexes, IEnumerable<CodeObject> nameOnly, SearchQuery query) =>
        CodeSearch.Find(indexes, nameOnly, query, CancellationToken.None);

    [Fact]
    public void Plain_search_is_case_insensitive_across_name_and_code()
    {
        var index = new CodeIndex("AeroOps", new[]
        {
            new CodeObject(1, "AeroOps", "ops", "GetFlightLegs", CodeKind.Procedure, null,
                "CREATE PROCEDURE ops.GetFlightLegs AS SELECT FlightLegId FROM ops.FlightLeg;", Modified),
        }, Modified, 1);

        var result = Find(new[] { index }, Array.Empty<CodeObject>(), Query("flightlegid"));

        Assert.Null(result.Error);
        var hit = Assert.Single(result.Hits);
        Assert.Equal("Code", hit.MatchKind);
        Assert.Equal(1, hit.HitCount);
    }

    [Fact]
    public void Whole_word_does_not_match_a_longer_identifier()
    {
        var index = new CodeIndex("AeroOps", new[]
        {
            new CodeObject(1, "AeroOps", "ops", "GetFlightLegs", CodeKind.Procedure, null,
                "SELECT FlightLegIdx FROM ops.FlightLeg;", Modified),
        }, Modified, 1);

        var result = Find(new[] { index }, Array.Empty<CodeObject>(), Query("FlightLegId", wholeWord: true));

        Assert.Empty(result.Hits);
    }

    [Fact]
    public void Whole_word_does_not_match_a_variable_prefixed_with_at_sign()
    {
        var index = new CodeIndex("AeroOps", new[]
        {
            new CodeObject(1, "AeroOps", "ops", "GetFlightLegs", CodeKind.Procedure, null,
                "DECLARE @FlightLegId INT;", Modified),
        }, Modified, 1);

        var result = Find(new[] { index }, Array.Empty<CodeObject>(), Query("FlightLegId", wholeWord: true));

        Assert.Empty(result.Hits);
    }

    [Fact]
    public void Whole_word_matches_a_standalone_identifier()
    {
        var index = new CodeIndex("AeroOps", new[]
        {
            new CodeObject(1, "AeroOps", "ops", "GetFlightLegs", CodeKind.Procedure, null,
                "SELECT FlightLegId FROM ops.FlightLeg WHERE FlightLegId > 0;", Modified),
        }, Modified, 1);

        var result = Find(new[] { index }, Array.Empty<CodeObject>(), Query("FlightLegId", wholeWord: true, matchOn: MatchOn.Code));

        var hit = Assert.Single(result.Hits);
        Assert.Equal(2, hit.HitCount);
    }

    [Fact]
    public void Whole_word_rejects_an_embedded_candidate_but_keeps_a_later_standalone_one()
    {
        var definition = "SELECT FlightLegId\n, Id FROM ops.FlightLeg;";
        var index = new CodeIndex("AeroOps", new[]
        {
            new CodeObject(1, "AeroOps", "ops", "GetFlightLegs", CodeKind.Procedure, null, definition, Modified),
        }, Modified, 1);

        var result = Find(new[] { index }, Array.Empty<CodeObject>(), Query("Id", wholeWord: true, matchOn: MatchOn.Code));

        var hit = Assert.Single(result.Hits);
        Assert.Equal(1, hit.HitCount);
        Assert.Equal(2, hit.FirstLine);
        Assert.Equal((definition.IndexOf(" Id ", StringComparison.Ordinal) + 1, 2), Assert.Single(CodeSearch.Matches(definition, Query("Id", wholeWord: true))));
    }

    [Fact]
    public void Wildcard_star_matches_any_run_of_characters()
    {
        var nameOnly = new[]
        {
            new CodeObject(1, "AeroOps", "ops", "FlightLegId", CodeKind.Column, "ops.FlightLeg", null, Modified),
        };

        var result = Find(Array.Empty<CodeIndex>(), nameOnly, Query("Flight*Id", PatternMode.Wildcards, matchOn: MatchOn.Name));

        var hit = Assert.Single(result.Hits);
        Assert.Equal("Column", hit.MatchKind);
    }

    [Fact]
    public void Wildcard_question_mark_matches_exactly_one_character()
    {
        var nameOnly = new[]
        {
            new CodeObject(1, "AeroOps", "ops", "FlightLeg", CodeKind.Table, null, null, Modified),
        };

        var result = Find(Array.Empty<CodeIndex>(), nameOnly, Query("Fl?ghtLeg", PatternMode.Wildcards, matchOn: MatchOn.Name));

        var hit = Assert.Single(result.Hits);
        Assert.Equal(CodeKind.Table, hit.Object.Kind);
    }

    [Fact]
    public void Wildcard_bracket_escape_matches_a_literal_star()
    {
        var index = new CodeIndex("AeroOps", new[]
        {
            new CodeObject(1, "AeroOps", "ops", "Calc", CodeKind.Function, null, "SELECT a * b;", Modified),
        }, Modified, 1);

        var result = Find(new[] { index }, Array.Empty<CodeObject>(), Query("a [*] b", PatternMode.Wildcards, matchOn: MatchOn.Code));

        var hit = Assert.Single(result.Hits);
        Assert.Equal(1, hit.HitCount);
    }

    [Fact]
    public void Regex_mode_matches_a_pattern()
    {
        var index = new CodeIndex("AeroOps", new[]
        {
            new CodeObject(1, "AeroOps", "ops", "GetFlightLegs", CodeKind.Procedure, null,
                "SELECT FlightLegId, BookingId FROM ops.FlightLeg;", Modified),
        }, Modified, 1);

        var result = Find(new[] { index }, Array.Empty<CodeObject>(), Query(@"Flight\w+Id", PatternMode.Regex, matchOn: MatchOn.Code));

        Assert.Null(result.Error);
        var hit = Assert.Single(result.Hits);
        Assert.Equal(1, hit.HitCount);
    }

    [Fact]
    public void Invalid_regex_reports_an_error_without_throwing()
    {
        var result = Find(Array.Empty<CodeIndex>(), Array.Empty<CodeObject>(), Query("(unterminated", PatternMode.Regex));

        Assert.Empty(result.Hits);
        Assert.NotNull(result.Error);
        Assert.StartsWith("Invalid pattern: ", result.Error);
    }

    [Fact]
    public void A_catastrophically_backtracking_regex_times_out_as_an_error_not_an_exception()
    {
        var index = new CodeIndex("AeroOps", new[]
        {
            new CodeObject(1, "AeroOps", "ops", "GetFlightLegs", CodeKind.Procedure, null,
                new string('a', 40) + "!", Modified),
        }, Modified, 1);

        var result = Find(new[] { index }, Array.Empty<CodeObject>(), Query("(a+)+$", PatternMode.Regex, matchOn: MatchOn.Code));

        Assert.Empty(result.Hits);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public void MatchOn_both_reports_a_name_row_and_a_code_row_with_name_first()
    {
        var index = new CodeIndex("AeroOps", new[]
        {
            new CodeObject(1, "AeroOps", "ops", "FlightLeg", CodeKind.View, null,
                "CREATE VIEW ops.FlightLeg AS SELECT 1;", Modified),
        }, Modified, 1);

        var result = Find(new[] { index }, Array.Empty<CodeObject>(), Query("FlightLeg", matchOn: MatchOn.Both));

        Assert.Equal(2, result.Hits.Count);
        Assert.Equal("Name", result.Hits[0].MatchKind);
        Assert.Equal("Code", result.Hits[1].MatchKind);
    }

    [Fact]
    public void MatchOn_name_ignores_code_only_matches()
    {
        var index = new CodeIndex("AeroOps", new[]
        {
            new CodeObject(1, "AeroOps", "ops", "GetBookings", CodeKind.Procedure, null,
                "SELECT * FROM crm.Booking WHERE FlightLegId = 1;", Modified),
        }, Modified, 1);

        var result = Find(new[] { index }, Array.Empty<CodeObject>(), Query("FlightLegId", matchOn: MatchOn.Name));

        Assert.Empty(result.Hits);
    }

    [Fact]
    public void Kinds_filter_restricts_to_the_requested_kinds()
    {
        var nameOnly = new[]
        {
            new CodeObject(1, "AeroOps", "ops", "FlightLeg", CodeKind.Table, null, null, Modified),
            new CodeObject(2, "AeroOps", "ops", "FlightLegId", CodeKind.Column, "ops.FlightLeg", null, Modified),
        };

        var result = Find(Array.Empty<CodeIndex>(), nameOnly, Query("FlightLeg", kinds: new[] { CodeKind.Column }));

        var hit = Assert.Single(result.Hits);
        Assert.Equal(CodeKind.Column, hit.Object.Kind);
    }

    [Fact]
    public void Databases_filter_restricts_to_the_requested_databases()
    {
        var indexes = new[]
        {
            new CodeIndex("AeroOps", new[] { new CodeObject(1, "AeroOps", "ops", "GetFlightLegs", CodeKind.Procedure, null, "...", Modified) }, Modified, 1),
            new CodeIndex("AeroOpsArchive", new[] { new CodeObject(2, "AeroOpsArchive", "ops", "GetFlightLegs", CodeKind.Procedure, null, "...", Modified) }, Modified, 1),
        };

        var result = Find(indexes, Array.Empty<CodeObject>(), Query("GetFlightLegs", matchOn: MatchOn.Name, databases: new[] { "AeroOps" }));

        var hit = Assert.Single(result.Hits);
        Assert.Equal("AeroOps", hit.Object.Database);
    }

    [Fact]
    public void Column_hits_carry_the_table_as_parent_and_kind_column()
    {
        var nameOnly = new[]
        {
            new CodeObject(1, "AeroOps", "ops", "FlightLegId", CodeKind.Column, "ops.FlightLeg", null, Modified),
        };

        var result = Find(Array.Empty<CodeIndex>(), nameOnly, Query("FlightLegId", matchOn: MatchOn.Name));

        var hit = Assert.Single(result.Hits);
        Assert.Equal("Column", hit.MatchKind);
        Assert.Equal(CodeKind.Column, hit.Object.Kind);
        Assert.Equal("ops.FlightLeg", hit.Object.Parent);
    }

    [Fact]
    public void An_encrypted_module_matches_only_by_name()
    {
        var index = new CodeIndex("AeroOps", new[]
        {
            new CodeObject(1, "AeroOps", "crm", "GetBookings", CodeKind.Procedure, null, null, Modified),
        }, Modified, 1);

        var result = Find(new[] { index }, Array.Empty<CodeObject>(), Query("Bookings", matchOn: MatchOn.Both));

        var hit = Assert.Single(result.Hits);
        Assert.Equal("Name", hit.MatchKind);
    }

    [Fact]
    public void A_name_only_duplicate_of_an_indexed_object_is_reported_once_and_keeps_the_code()
    {
        var index = new CodeIndex("AeroOps", new[]
        {
            new CodeObject(1, "AeroOps", "ops", "GetFlightLegs", CodeKind.Procedure, null,
                "CREATE PROCEDURE ops.GetFlightLegs AS SELECT 1;", Modified),
        }, Modified, 1);
        var nameOnly = new[]
        {
            new CodeObject(999, "AeroOps", "ops", "GetFlightLegs", CodeKind.Procedure, null, null, Modified),
        };

        var result = Find(new[] { index }, nameOnly, Query("GetFlightLegs", matchOn: MatchOn.Name));

        var hit = Assert.Single(result.Hits);
        Assert.Equal(1, hit.Object.ObjectId); // the indexed object, not the catalog stub
    }

    [Fact]
    public void Columns_with_the_same_name_in_different_tables_of_the_same_schema_are_all_reported()
    {
        var nameOnly = new[]
        {
            new CodeObject(1, "AeroOps", "ops", "FlightLegId", CodeKind.Column, "ops.FlightLeg", null, Modified),
            new CodeObject(2, "AeroOps", "crm", "FlightLegId", CodeKind.Column, "crm.Booking", null, Modified),
            new CodeObject(3, "AeroOps", "ops", "FlightLegId", CodeKind.Column, "ops.Gate", null, Modified),
        };

        var result = Find(Array.Empty<CodeIndex>(), nameOnly, Query("FlightLegId", matchOn: MatchOn.Name));

        Assert.Equal(3, result.Hits.Count);
        Assert.Contains(result.Hits, h => h.Object.Parent == "ops.FlightLeg");
        Assert.Contains(result.Hits, h => h.Object.Parent == "crm.Booking");
        Assert.Contains(result.Hits, h => h.Object.Parent == "ops.Gate");
    }

    [Fact]
    public void Detail_is_trimmed_centred_on_the_hit_and_at_most_200_characters()
    {
        var filler = new string('x', 300);
        var definition = $"SELECT 1; -- {filler} FlightLegId {filler}";
        var index = new CodeIndex("AeroOps", new[]
        {
            new CodeObject(1, "AeroOps", "ops", "GetFlightLegs", CodeKind.Procedure, null, definition, Modified),
        }, Modified, 1);

        var result = Find(new[] { index }, Array.Empty<CodeObject>(), Query("FlightLegId", matchOn: MatchOn.Code));

        var hit = Assert.Single(result.Hits);
        Assert.True(hit.Detail.Length <= 200, $"length was {hit.Detail.Length}");
        Assert.Contains("FlightLegId", hit.Detail);
        Assert.StartsWith("…", hit.Detail);
        Assert.EndsWith("…", hit.Detail);
    }

    [Fact]
    public void First_line_is_one_based_for_a_match_on_a_later_line()
    {
        var definition = "CREATE PROCEDURE ops.GetFlightLegs\nAS\nSELECT FlightLegId FROM ops.FlightLeg;";
        var index = new CodeIndex("AeroOps", new[]
        {
            new CodeObject(1, "AeroOps", "ops", "GetFlightLegs", CodeKind.Procedure, null, definition, Modified),
        }, Modified, 1);

        var result = Find(new[] { index }, Array.Empty<CodeObject>(), Query("FlightLegId", matchOn: MatchOn.Code));

        var hit = Assert.Single(result.Hits);
        Assert.Equal(3, hit.FirstLine);
        Assert.Equal("SELECT FlightLegId FROM ops.FlightLeg;", hit.Detail);
    }

    [Fact]
    public void Hit_count_counts_every_occurrence_in_the_matched_field()
    {
        var definition = "SELECT FlightLegId, FlightLegId, FlightLegId FROM ops.FlightLeg;";
        var index = new CodeIndex("AeroOps", new[]
        {
            new CodeObject(1, "AeroOps", "ops", "GetFlightLegs", CodeKind.Procedure, null, definition, Modified),
        }, Modified, 1);

        var result = Find(new[] { index }, Array.Empty<CodeObject>(), Query("FlightLegId", matchOn: MatchOn.Code));

        Assert.Equal(3, Assert.Single(result.Hits).HitCount);
    }

    [Fact]
    public void Plain_matches_do_not_overlap()
    {
        var nameOnly = new[]
        {
            new CodeObject(1, "AeroOps", "ops", "aaaa", CodeKind.Table, null, null, Modified),
        };

        var result = Find(Array.Empty<CodeIndex>(), nameOnly, Query("aa", matchOn: MatchOn.Name));

        Assert.Equal(2, Assert.Single(result.Hits).HitCount);
    }

    [Fact]
    public void Per_database_limit_caps_hits_and_reports_the_truncated_count()
    {
        var objects = Enumerable.Range(0, 5)
            .Select(i => new CodeObject(i, "AeroOps", "ops", $"FlightLeg{i}", CodeKind.Table, null, null, Modified))
            .ToArray();

        var result = Find(Array.Empty<CodeIndex>(), objects, Query("FlightLeg", matchOn: MatchOn.Name, perDatabaseLimit: 2));

        Assert.Equal(2, result.Hits.Count);
        Assert.Equal(3, result.TruncatedPerDatabase["AeroOps"]);
    }

    [Fact]
    public void Zero_per_database_limit_means_no_cap()
    {
        var objects = Enumerable.Range(0, 5)
            .Select(i => new CodeObject(i, "AeroOps", "ops", $"FlightLeg{i}", CodeKind.Table, null, null, Modified))
            .ToArray();

        var result = Find(Array.Empty<CodeIndex>(), objects, Query("FlightLeg", matchOn: MatchOn.Name, perDatabaseLimit: 0));

        Assert.Equal(5, result.Hits.Count);
        Assert.Empty(result.TruncatedPerDatabase);
    }

    [Fact]
    public void Results_are_ordered_by_database_then_match_kind_then_kind_then_schema_name()
    {
        var indexes = new[]
        {
            new CodeIndex("AeroOpsArchive", new[]
            {
                new CodeObject(1, "AeroOpsArchive", "ops", "FlightLeg", CodeKind.View, null, "-- FlightLeg code", Modified),
            }, Modified, 1),
            new CodeIndex("AeroOps", new[]
            {
                new CodeObject(2, "AeroOps", "ops", "FlightLeg", CodeKind.View, null, "-- FlightLeg code", Modified),
                new CodeObject(3, "AeroOps", "crm", "FlightLeg", CodeKind.Procedure, null, "-- FlightLeg code", Modified),
            }, Modified, 1),
        };
        var nameOnly = new[]
        {
            new CodeObject(4, "AeroOps", "ops", "FlightLegId", CodeKind.Column, "ops.FlightLeg", null, Modified),
        };

        var result = Find(indexes, nameOnly, Query("FlightLeg", matchOn: MatchOn.Both));

        // database order follows the order `indexes` was given: AeroOpsArchive, then AeroOps
        Assert.Equal("AeroOpsArchive", result.Hits[0].Object.Database);
        Assert.All(result.Hits.TakeWhile(h => h.Object.Database == "AeroOpsArchive"), h => Assert.Equal("AeroOpsArchive", h.Object.Database));

        var aeroOps = result.Hits.Where(h => h.Object.Database == "AeroOps").ToList();
        // Name/Column hits before Code hits
        var firstCodeIndex = aeroOps.FindIndex(h => h.MatchKind == "Code");
        Assert.All(aeroOps.Take(firstCodeIndex), h => Assert.NotEqual("Code", h.MatchKind));
        // within the name-ish hits, Column (ComputedColumn.Column kind) sorts after plain Name hits
        var nameHits = aeroOps.Where(h => h.MatchKind == "Name").ToList();
        var columnHits = aeroOps.Where(h => h.MatchKind == "Column").ToList();
        Assert.True(aeroOps.IndexOf(nameHits[0]) < aeroOps.IndexOf(columnHits[0]));
    }

    [Fact]
    public void Empty_or_whitespace_query_yields_no_hits_and_no_error()
    {
        var index = new CodeIndex("AeroOps", new[]
        {
            new CodeObject(1, "AeroOps", "ops", "GetFlightLegs", CodeKind.Procedure, null, "SELECT 1;", Modified),
        }, Modified, 1);

        var result = Find(new[] { index }, Array.Empty<CodeObject>(), Query("   "));

        Assert.Empty(result.Hits);
        Assert.Null(result.Error);
    }

    [Fact]
    public void Cancellation_stops_the_search()
    {
        var objects = Enumerable.Range(0, 10)
            .Select(i => new CodeObject(i, "AeroOps", "ops", $"FlightLeg{i}", CodeKind.Table, null, null, Modified))
            .ToArray();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() =>
            CodeSearch.Find(Array.Empty<CodeIndex>(), objects, Query("FlightLeg", matchOn: MatchOn.Name), cts.Token));
    }

    [Fact]
    public void Matches_returns_positions_for_the_preview_without_throwing_on_a_bad_pattern()
    {
        var positions = CodeSearch.Matches("SELECT FlightLegId FROM ops.FlightLeg;", Query("FlightLeg", matchOn: MatchOn.Code));
        Assert.Equal(2, positions.Count);

        var none = CodeSearch.Matches("anything", Query("(bad", PatternMode.Regex));
        Assert.Empty(none);
    }

    [Fact]
    [Trait("Category", "Perf")]
    public void Plain_search_over_ten_thousand_objects_and_forty_megabytes_is_fast()
    {
        const int objectCount = 10_000;
        const int definitionLength = 4_000; // ~40 MB total

        var filler = "SELECT col FROM ops.FlightLeg WHERE x = 1; "; // 44 chars, repeats cleanly
        var repeats = definitionLength / filler.Length;
        var baseDefinition = string.Concat(Enumerable.Repeat(filler, repeats));

        var objects = new List<CodeObject>(objectCount);
        for (var i = 0; i < objectCount; i++)
        {
            var definition = i % 2000 == 0 ? baseDefinition + " AeroOpsArchiveMarker " : baseDefinition;
            objects.Add(new CodeObject(i, "AeroOps", "ops", $"Proc{i}", CodeKind.Procedure, null, definition, Modified));
        }

        var index = new CodeIndex("AeroOps", objects, Modified, 1);
        var query = Query("AeroOpsArchiveMarker", matchOn: MatchOn.Code);

        Find(new[] { index }, Array.Empty<CodeObject>(), query); // JIT warm-up

        // The best of three: the other tests running at the same time slow some runs down, a slow search slows all of them.
        var best = long.MaxValue;
        for (var run = 0; run < 3; run++)
        {
            var watch = Stopwatch.StartNew();
            var result = Find(new[] { index }, Array.Empty<CodeObject>(), query);
            best = Math.Min(best, watch.ElapsedMilliseconds);

            Assert.Null(result.Error);
            Assert.Equal(5, result.Hits.Count);
        }

        Assert.True(best < 150, $"took {best} ms");
    }
}
