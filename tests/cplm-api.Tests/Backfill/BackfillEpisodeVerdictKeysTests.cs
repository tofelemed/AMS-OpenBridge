// CHG-235 (data-gap backfill, Task 4.1, review follow-up): the episode rebuild reads only CplmEventFrameService.VerdictKeys
// from a stored payload (Data/BackfillEpisodeSql: jsonb_strip_nulls(jsonb_build_object(key, payload->key, ...))). If the live
// parser starts reading a key the list lacks, the rebuild would map rows differently from live without any error - these
// tests fail instead.
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Traverse.CplmApi.BackgroundServices;
using Traverse.CplmApi.Services;
using Xunit;

namespace Traverse.CplmApi.Tests.Backfill;

public sealed class BackfillEpisodeVerdictKeysTests
{
    [Fact]
    public void VerdictKeys_names_every_payload_key_the_verdict_parser_reads()
    {
        var source = File.ReadAllText(PlainCplmDb.RepoFile("src", "services", "cplm-api", "BackgroundServices", "CplmEventFrameService.cs"));
        var from = source.IndexOf("internal static bool IsLiveVerdict(", StringComparison.Ordinal);
        var to = source.IndexOf("private async Task<bool> ApplyAsync(", StringComparison.Ordinal);   // CHG-238: returns usable / not
        from.Should().BePositive("IsLiveVerdict and ToVerdict are the parser the rebuild shares");
        to.Should().BeGreaterThan(from, "ToVerdict sits between IsLiveVerdict and ApplyAsync");
        var parser = source[from..to];

        var read = Regex.Matches(parser, @"Get(?:String|Double|NullableDouble|Long|Timestamp)\(root,\s*""([^""]+)""\)|TryGetProperty\(""([^""]+)""")
            .Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value)
            .ToHashSet(StringComparer.Ordinal);

        read.Count.Should().BeGreaterThan(15, "the scan must find the parser's reads (a wrong pattern would pass empty)");
        CplmEventFrameService.VerdictKeys.Should().BeEquivalentTo(read,
            "every key the parser reads is projected from the stored payload, and the list names nothing else");
    }

    [Theory]
    [InlineData("LIVE", true)]
    [InlineData("BACKFILL", false)]
    public void A_full_payload_and_its_projection_give_the_same_verdict(string purpose, bool live)
    {
        var full = FullPayload(purpose);
        var projected = Project(full);

        Same(full, projected);
        Parse(projected, CplmEventFrameService.IsLiveVerdict).Should().Be(live);
        projected.Length.Should().BeLessThan(full.Length / 2, "the large fields stay in the database");
    }

    [Fact]
    public void A_legacy_payload_and_its_projection_give_the_same_verdict()
    {
        // tagId, camelCase versions and support from samples x period: the parser's fallbacks
        var legacy = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["tagId"] = "LIC-201", ["diagnosis"] = "SUSPECTED_OSCILLATION", ["confidence"] = 0.61, ["severity"] = null,
            ["windowStartMs"] = 1763596800000L, ["windowEndMs"] = 1763611200000L, ["sample_count"] = 2400, ["sample_period_sec"] = 5.0,
            ["calculationVersion"] = "2.9.0", ["dynamicsProfileVersion"] = "1.4.0", ["gate_statuses"] = new[] { "G0:PASS", "G5:FAIL" },
        });

        Same(legacy, Project(legacy));
    }

    private static void Same(string payload, string projected)
    {
        var a = Parse(payload, CplmEventFrameService.ToVerdict)!;
        var b = Parse(projected, CplmEventFrameService.ToVerdict)!;
        a.Should().NotBeNull();
        (b with { MethodRunIds = null, Disqualifiers = null }).Should().Be(a with { MethodRunIds = null, Disqualifiers = null });
        (b.MethodRunIds ?? Array.Empty<Guid>()).Should().Equal(a.MethodRunIds ?? Array.Empty<Guid>());
        (b.Disqualifiers ?? Array.Empty<string>()).Should().Equal(a.Disqualifiers ?? Array.Empty<string>());   // CHG-422
        Parse(projected, CplmEventFrameService.IsLiveVerdict).Should().Be(Parse(payload, CplmEventFrameService.IsLiveVerdict));
    }

    private static T Parse<T>(string json, Func<JsonElement, T> read)
    {
        using var doc = JsonDocument.Parse(json);
        return read(doc.RootElement);
    }

    /// <summary>A fused gate result as the engine sends it: every key the parser reads, with no default value, plus large
    /// fields it never reads.</summary>
    private static string FullPayload(string purpose) => JsonSerializer.Serialize(new Dictionary<string, object?>
    {
        ["loop_id"] = "FIC-101", ["window_kind"] = "12h", ["diagnosis"] = "CONFIRMED_STICTION", ["confidence"] = 0.87,
        ["severity"] = "MEDIUM", ["windowStartMs"] = 1763553600000L, ["windowEndMs"] = 1763596800000L,
        ["qualified_support_ms"] = 39_600_000L, ["sample_count"] = 8640, ["sample_period_sec"] = 5.0, ["recovery_support_s"] = 21600.0,
        ["result_revision"] = 3, ["calculation_version"] = "3.1.0", ["dynamics_profile_version"] = "2.2.0",
        ["purpose"] = purpose, ["calculation_source"] = "flink", ["analysis_run_id"] = Guid.NewGuid().ToString(),
        ["method_run_ids"] = new Dictionary<string, string>
        {
            ["G0"] = "6b1d5a52-6f3b-4a4e-9b8e-1f2a3c4d5e60", ["G5"] = "7c2e6b63-7a4c-4b5f-8c9f-2a3b4c5d6e71", ["G7"] = "not-a-uuid",
        },
        ["gate_statuses"] = Enumerable.Range(0, 17).ToDictionary(i => $"G{i}", i => i % 3 == 0 ? "PASS" : "FAIL"),
        ["features"] = Enumerable.Range(0, 200).Select(i => i * 0.137).ToArray(),
        ["bundle_hash"] = "profile:fic:9f1c", ["persistence_windows_required"] = "3",
    });

    /// <summary>What BackfillEpisodeSql.Verdicts selects: only VerdictKeys, JSON nulls stripped (jsonb_strip_nulls).</summary>
    private static string Project(string payload)
    {
        var source = JsonNode.Parse(payload)!.AsObject();
        var projected = new JsonObject();
        foreach (var key in CplmEventFrameService.VerdictKeys)
            if (source.TryGetPropertyValue(key, out var value) && value is not null) projected[key] = StripNulls(value.DeepClone());
        return projected.ToJsonString();
    }

    private static JsonNode StripNulls(JsonNode node)
    {
        if (node is not JsonObject obj) return node;
        foreach (var key in obj.Where(p => p.Value is null).Select(p => p.Key).ToList()) obj.Remove(key);
        foreach (var (_, child) in obj) if (child is not null) StripNulls(child);
        return obj;
    }
}
