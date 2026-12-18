// Loop types Phase 3 (CHG-293 / CHG-294): the CASCADE_PAIR_RESPONSE record the Response job writes beside its G12 results -
// parsing and validation, and the "did the structure's ratio change" rule that decides a republish. Pure, no database.
using System.Text.Json;
using FluentAssertions;
using Traverse.CplmApi.Services.Structures;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class CascadePairRecordTests
{
    internal static readonly Guid Pair = Guid.Parse("0d6c1a77-1111-5222-8333-444455556666");
    internal static readonly Guid Structure = Guid.Parse("6f1c2a5e-0000-4000-8000-000000000001");
    internal static readonly Guid InnerEvent = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    internal static readonly Guid OuterEvent = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");

    /// <summary>The contract record (loop-types Phase 3), every field filled.</summary>
    internal static string Record(string? pairId = null, string? structureId = null, string purpose = "LIVE", bool withModels = true,
        object? speedRatio = null, string state = "GOOD", string? reason = null, long computedAtMs = 1_734_500_300_000)
        => JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["record_kind"] = "CASCADE_PAIR_RESPONSE", ["method_id"] = "cascade-pair-response/v1", ["contract_version"] = "v1",
            ["pair_record_id"] = pairId ?? Pair.ToString(), ["structure_id"] = structureId ?? Structure.ToString(),
            ["loop_id"] = "TIC10403", ["master_loop_id"] = "TIC10403", ["slave_loop_id"] = "FIC10402",
            ["speed_ratio"] = speedRatio ?? 5.2, ["speed_ratio_state"] = state, ["speed_ratio_reason"] = reason,
            ["speed_ratio_basis"] = "MODEL", ["ratio_lower_bound"] = null,
            ["inner"] = withModels ? Model("FIC10402", InnerEvent, 2.0, 8.0) : null,
            ["outer"] = withModels ? Model("TIC10403", OuterEvent, 12.0, null) : null,
            ["thresholds"] = new Dictionary<string, object> { ["good"] = 4.0, ["preferred"] = 10.0, ["poor_max"] = 3.0 },
            ["computed_at_ms"] = computedAtMs, ["purpose"] = purpose, ["sourceCommit"] = "abc", ["jarSha256"] = "def",
        });

    private static Dictionary<string, object?> Model(string loop, Guid eventId, double? dead, double? tau) => new()
    {
        ["loop_id"] = loop, ["event_id"] = eventId.ToString(), ["method_run_id"] = Guid.NewGuid().ToString(), ["model_state"] = "VALIDATED",
        ["family"] = "FOPDT", ["dead_time_s"] = dead, ["time_constant_s"] = tau, ["effective_time_s"] = dead + (tau ?? 0),
        ["effective_time_basis"] = "DEAD_TIME_PLUS_LAGS", ["sample_grid_s"] = 1.0, ["t0_ms"] = 1_734_500_000_000L, ["t_end_ms"] = 1_734_500_300_000L,
    };

    private static CascadePairRecord? Parse(string json) => CascadePairRecord.TryParse(JsonDocument.Parse(json).RootElement, json);

    [Fact]
    public void A_good_record_parses_every_field()
    {
        var json = Record();
        var r = Parse(json)!;
        r.PairRecordId.Should().Be(Pair);
        r.StructureId.Should().Be(Structure);
        r.MasterLoopId.Should().Be("TIC10403");
        r.SlaveLoopId.Should().Be("FIC10402");
        r.SpeedRatio.Should().Be(5.2);
        r.State.Should().Be("GOOD");
        r.Reason.Should().BeNull();
        r.Basis.Should().Be("MODEL");
        r.RatioLowerBound.Should().BeNull();
        r.InnerEventId.Should().Be(InnerEvent);
        r.OuterEventId.Should().Be(OuterEvent);
        r.InnerModelState.Should().Be("VALIDATED");
        r.OuterModelState.Should().Be("VALIDATED");
        r.ComputedAtMs.Should().Be(1_734_500_300_000);
        r.Purpose.Should().Be("LIVE");
        r.Json.Should().BeSameAs(json, "the record is stored verbatim");
        r.Members().Should().Equal("TIC10403", "FIC10402");
    }

    [Fact]
    public void Null_numbers_and_missing_models_parse_as_null()
    {
        var r = Parse(Record(withModels: false, speedRatio: JsonDocument.Parse("null").RootElement, state: "NOT_RESOLVABLE", reason: "INNER_MODEL_MISSING"))!;
        r.SpeedRatio.Should().BeNull();
        r.State.Should().Be("NOT_RESOLVABLE");
        r.Reason.Should().Be("INNER_MODEL_MISSING");
        r.InnerEventId.Should().BeNull();
        r.OuterEventId.Should().BeNull();
        r.InnerModelState.Should().BeNull();
        r.OuterModelState.Should().BeNull();
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("not-a-uuid", null)]
    [InlineData(null, "")]
    [InlineData(null, "not-a-uuid")]
    public void A_record_without_a_pair_or_structure_id_is_malformed(string? pairId, string? structureId) =>
        Parse(Record(pairId: pairId, structureId: structureId)).Should().BeNull();

    [Fact]
    public void A_non_object_record_is_malformed() => Parse("[1,2]").Should().BeNull();

    [Fact]
    public void Missing_optional_fields_take_their_defaults()
    {
        var json = $$"""{"record_kind":"CASCADE_PAIR_RESPONSE","pair_record_id":"{{Pair}}","structure_id":"{{Structure}}","loop_id":"TIC1"}""";
        var r = Parse(json)!;
        r.State.Should().Be("NOT_RESOLVABLE");
        r.Basis.Should().Be("MODEL");
        r.Purpose.Should().Be("LIVE");
        r.ComputedAtMs.Should().Be(0);
        r.MasterLoopId.Should().Be("TIC1", "the record key is the master");
        r.Members().Should().Equal("TIC1");
    }

    [Fact]
    public void Only_the_pair_kind_is_a_pair_record()
    {
        CascadePairRecord.IsPairRecord(Record()).Should().BeTrue();
        CascadePairRecord.IsPairRecord("""{"event_id":"x","method_run_id":"y","cascade":{"role":"MASTER"}}""").Should().BeFalse();
        CascadePairRecord.IsPairRecord("""{"note":"CASCADE_PAIR_RESPONSE"}""").Should().BeFalse("the marker must be the record_kind");
        CascadePairRecord.IsPairRecord("not json CASCADE_PAIR_RESPONSE").Should().BeFalse();
    }

    // ── the republish decision (CHG-294) ──

    [Fact]
    public void The_first_record_of_a_structure_is_a_change() =>
        CascadePairRules.Changed(null, new CascadePairSummary("GOOD", 5.2, null)).Should().BeTrue();

    [Fact]
    public void Nothing_before_and_nothing_after_is_no_change() => CascadePairRules.Changed(null, null).Should().BeFalse();

    [Theory]
    [InlineData(5.24, 5.16, false)]   // both 5.2
    [InlineData(5.2, 5.26, true)]     // 5.2 -> 5.3
    [InlineData(5.25, 5.3, false)]    // 5.25 rounds away from zero to 5.3
    public void Values_compare_at_one_decimal(double before, double after, bool changed) =>
        CascadePairRules.Changed(new CascadePairSummary("GOOD", before, null), new CascadePairSummary("GOOD", after, null)).Should().Be(changed);

    [Fact]
    public void A_state_reason_or_null_value_change_is_a_change()
    {
        var good = new CascadePairSummary("GOOD", 5.2, null);
        CascadePairRules.Changed(good, good with { State = "ACCEPTABLE" }).Should().BeTrue();
        CascadePairRules.Changed(good, good with { Reason = "SAMPLES_TOO_SLOW" }).Should().BeTrue();
        CascadePairRules.Changed(good, good with { Value = null }).Should().BeTrue();
        CascadePairRules.Changed(good, new CascadePairSummary("GOOD", 5.2, null)).Should().BeFalse("same state, value and reason");
        var unresolved = new CascadePairSummary("NOT_RESOLVABLE", null, "INNER_MODEL_MISSING");
        CascadePairRules.Changed(unresolved, unresolved with { }).Should().BeFalse();
    }
}
