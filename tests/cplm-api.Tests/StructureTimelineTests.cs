// Loop types Phase 4 (CHG-345): the structure each loop had over a past range, reconstructed exactly as the live envelope
// carried it, for a backfill recalculation (--structures-b64 / --context-loops-b64), a historical replay and an on-demand
// evaluation ("structures" / "context_loops"). A run of standalone loops gets nothing: its arguments and request are unchanged.
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Backfill;
using Traverse.CplmApi.Services.OnDemand;
using Traverse.CplmApi.Services.Structures;
using Xunit;
using static Traverse.CplmApi.Tests.Backfill.BackfillRecalcPlannerTests;

namespace Traverse.CplmApi.Tests;

public sealed class StructureTimelineTests
{
    private static readonly Guid Sid = Guid.Parse("6f1c2a5e-0000-4000-8000-000000000001");
    private static readonly DateTime B = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly long Bms = new DateTimeOffset(B).ToUnixTimeMilliseconds();
    private const long H = 3_600_000L;

    private static readonly TimelineMember[] Members =
    {
        new(Sid, "FIC-1", "SLAVE", "VALVE"), new(Sid, "TIC-1", "MASTER", "SLAVE_SP"),
    };

    private static readonly Dictionary<string, string?> Modes = new() { ["FIC-1"] = "CAS", ["TIC-1"] = null };

    private static TimelineStructure S(string status = "CONFIRMED", DateTime? validFrom = null, DateTime? confirmed = null,
        DateTime? validTo = null, DateTime? retired = null) =>
        new(Sid, "CASCADE", status, validFrom ?? B, validTo, confirmed ?? B, retired);

    private static IReadOnlyList<StructureSegment> Build(TimelineStructure s, long toMs, params TimelinePairRecord[] pairs) =>
        StructureTimeline.Build(new[] { "FIC-1" }, Bms, toMs, new[] { s }, Members, Modes, pairs);

    private static string Slave(EnvelopeSpeedRatio? ratio = null) => StructureEnvelope.StructureJson("CAS", new[]
    {
        new StructureEnvelope.Membership(Sid, "CASCADE", "SLAVE", "VALVE", B, new[] { new StructureEnvelope.Partner("TIC-1", "MASTER") }, ratio),
    });

    private static readonly string Empty = StructureEnvelope.StructureJson("CAS", null);

    private static TimelinePairRecord Ratio(long atMs, double value, string state = "OK", string? reason = null) =>
        new(Sid, Guid.NewGuid(), new EnvelopeSpeedRatio(value, state, "STEP_RESPONSE", reason, atMs, null, null));

    [Fact]
    public void A_structure_backdated_before_its_confirmation_is_in_force_from_the_confirmation()
    {
        var segments = Build(S(confirmed: B.AddHours(2)), Bms + 4 * H);
        var fic = segments.Where(s => s.LoopId == "FIC-1").ToList();
        fic.Should().Equal(new StructureSegment("FIC-1", Bms, Bms + 2 * H, Empty), new StructureSegment("FIC-1", Bms + 2 * H, null, Slave()));
        segments.Select(s => s.LoopId).Distinct().Should().Equal("FIC-1", "TIC-1");
        segments.Last().Structure.Should().Contain("\"role\":\"MASTER\"").And.Contain("\"normalMode\":null", "the partner's own registry mode");
        StructureTimeline.ContextLoopIds(segments, new[] { "fic-1" }).Should().Equal("TIC-1");
    }

    [Fact]
    public void A_retired_structure_ends_at_valid_to_else_at_retirement_and_one_never_confirmed_is_never_in_force()
    {
        Build(S("RETIRED", retired: B.AddHours(3)), Bms + 4 * H).Where(s => s.LoopId == "FIC-1").Should().Equal(
            new StructureSegment("FIC-1", Bms, Bms + 3 * H, Slave()), new StructureSegment("FIC-1", Bms + 3 * H, null, Empty));
        Build(S("RETIRED", validTo: B.AddHours(1), retired: B.AddHours(3)), Bms + 4 * H).First().ToMs.Should().Be(Bms + H);
        Build(S("PROPOSED"), Bms + 4 * H).Should().BeEmpty();
        StructureTimeline.InForce(new TimelineStructure(Sid, "CASCADE", "RETIRED", B, null, null, B.AddHours(1))).Should().BeNull();
        Build(S(validFrom: B.AddHours(5)), Bms + 4 * H).Should().BeEmpty("in force only after the range");
    }

    [Fact]
    public void Speed_ratios_follow_the_stores_republish_rule()
    {
        var a = Ratio(Bms + H, 2.04);
        var same = Ratio(Bms + 2 * H, 2.01);          // rounds to 2.0 as well: the store did not republish
        var b = Ratio(Bms + 3 * H, 3.0);
        StructureTimeline.Publications(new[] { b, same, a }).Should().Equal(a.Ratio, b.Ratio);
        Build(S(), Bms + 4 * H, a, same, b).Where(s => s.LoopId == "FIC-1").Should().Equal(
            new StructureSegment("FIC-1", Bms, Bms + H, Slave()),
            new StructureSegment("FIC-1", Bms + H, Bms + 3 * H, Slave(a.Ratio)),
            new StructureSegment("FIC-1", Bms + 3 * H, null, Slave(b.Ratio)));
        Slave(a.Ratio).Should().Contain("\"speedRatio\":{\"value\":2.04");
    }

    [Fact]
    public void A_ratio_published_before_the_range_applies_from_its_start_and_equal_periods_merge()
    {
        var before = Ratio(Bms - H, 1.5);
        Build(S(), Bms + 4 * H, before).Where(s => s.LoopId == "FIC-1").Should().Equal(new StructureSegment("FIC-1", Bms, null, Slave(before.Ratio)));
        // a ratio computed before the confirmation cuts nothing visible: the periods either side are equal and merge
        var early = Ratio(Bms + H, 1.5);
        Build(S(confirmed: B.AddHours(2)), Bms + 4 * H, early).Where(s => s.LoopId == "FIC-1").Should().Equal(
            new StructureSegment("FIC-1", Bms, Bms + 2 * H, Empty), new StructureSegment("FIC-1", Bms + 2 * H, null, Slave(early.Ratio)));
    }

    [Fact]
    public void Standalone_loops_get_no_segment_and_their_job_arguments_are_unchanged()
    {
        StructureTimeline.Build(new[] { "FIC-9" }, Bms, Bms + H, new[] { S() }, Members, Modes, Array.Empty<TimelinePairRecord>())
            .Should().BeEmpty();
        StructureTimeline.Build(new[] { "FIC-1" }, Bms, Bms, new[] { S() }, Members, Modes, Array.Empty<TimelinePairRecord>()).Should().BeEmpty();
        CplmRecomputeService.StructureArgs(null).Should().BeEmpty();
        CplmRecomputeService.StructureArgs(StructureTimelineInputs.None).Should().BeEmpty();
        var segment = Segment();
        Args(segment, null).Should().Be(Args(segment, StructureTimelineInputs.None));
        Args(segment, null).Should().NotContain("--structures-b64").And.NotContain("--context-loops-b64");
    }

    private static BackfillRecalcSegment Segment() =>
        BackfillRecalcPlanner.Plan(Info("2026-11-27T07:00Z", "2026-11-27T12:00Z", "2026-11-27T16:05Z"), new[] { Loop("FIC-1") }, 3,
            BackfillBundleHistory.None, Array.Empty<StoredGateWindow>()).Segments.First();

    private static string Args(BackfillRecalcSegment s, StructureTimelineInputs? inputs) =>
        CplmRecomputeService.BackfillArgs(s, Guid.Parse("00000000-0000-4000-8000-000000000009"), "kafka:9092", null, 2,
            Backfill.BackfillRecalcModeTests.Clock, structures: inputs);

    private static StructureTimelineInputs Inputs() => new(Build(S(), Bms + 4 * H),
        new[] { new ContextLoop("TIC-1", "hdpe", "TEMPERATURE", "root.hdpe.cpm.TIC_1", 5, null) });

    private static string Decode(string[] tokens, string flag) =>
        Encoding.UTF8.GetString(Convert.FromBase64String(tokens[Array.IndexOf(tokens, flag) + 1]));

    [Fact]
    public void A_cascade_runs_arguments_end_with_its_structures_and_context_loops()
    {
        var segment = Segment();
        var plain = Args(segment, null);
        var withPair = Args(segment, Inputs());
        withPair.Should().StartWith(plain + " --structures-b64 ");
        var tokens = withPair.Split(' ');
        var segments = JsonDocument.Parse(Decode(tokens, "--structures-b64")).RootElement;
        segments.GetArrayLength().Should().Be(2);
        var first = segments[0];
        first.EnumerateObject().Select(p => p.Name).Should().Equal("loop_id", "from_ms", "to_ms", "structure");
        (first.GetProperty("loop_id").GetString(), first.GetProperty("from_ms").GetInt64()).Should().Be(("FIC-1", Bms));
        first.GetProperty("to_ms").ValueKind.Should().Be(JsonValueKind.Null);
        first.GetProperty("structure").GetString().Should().Be(Slave());
        var context = JsonDocument.Parse(Decode(tokens, "--context-loops-b64")).RootElement[0];
        context.EnumerateObject().Select(p => p.Name).Should().Equal("loop_id", "site", "loop_type", "iotdb_device", "grid_seconds", "asset_uuid");
        (context.GetProperty("iotdb_device").GetString(), context.GetProperty("grid_seconds").GetInt32()).Should().Be(("root.hdpe.cpm.TIC_1", 5));

        var noContext = Inputs() with { ContextLoops = Array.Empty<ContextLoop>() };
        CplmRecomputeService.StructureArgs(noContext).Should().HaveCount(2).And.NotContain("--context-loops-b64");
    }

    [Fact]
    public void A_backfill_parts_structure_range_starts_at_the_response_warm_up()
    {
        var segment = Segment();
        CplmRecomputeService.BackfillStructureRange(segment).Should().Be((segment.ReadFromMs - 4 * H, segment.LastMarkMs));
    }

    [Fact]
    public void An_on_demand_request_adds_structures_and_context_loops_only_for_a_cascade_member()
    {
        var id = Guid.Parse("00000000-0000-4000-8000-000000000009");
        EvaluationRequest R(StructureTimelineInputs? s) => new(id, "FIC-1", "hdpe", "FLOW", new EvaluationWindow("12h", Bms, Bms + 4 * H),
            "root.hdpe.cpm.FIC_1", false, true, null, null, 3000, s);
        var plain = R(null).ToJson();
        R(StructureTimelineInputs.None).ToJson().Should().Be(plain);
        JsonDocument.Parse(plain).RootElement.EnumerateObject().Select(p => p.Name).Should().NotContain(new[] { "structures", "context_loops" });

        var json = JsonDocument.Parse(R(Inputs()).ToJson()).RootElement;
        json.EnumerateObject().Select(p => p.Name).TakeLast(2).Should().Equal("structures", "context_loops");
        json.GetProperty("structures").ValueKind.Should().Be(JsonValueKind.Array, "arrays, not base64");
        json.GetProperty("structures")[0].GetProperty("structure").GetString().Should().Be(Slave());
        json.GetProperty("context_loops")[0].GetProperty("loop_id").GetString().Should().Be("TIC-1");
        JsonDocument.Parse(R(Inputs() with { ContextLoops = Array.Empty<ContextLoop>() }).ToJson()).RootElement
            .TryGetProperty("context_loops", out _).Should().BeFalse();
    }

    // ---------------------------------------------------------------- CHG-349 window pair view
    private static readonly CascadeWindowStructure Structure = new(S(), "TIC-1 / FIC-1",
        new[] { new CascadeWindowMember("FIC-1", "SLAVE", "VALVE", "Feed flow"), new CascadeWindowMember("TIC-1", "MASTER", "SLAVE_SP", "Reactor T") });

    private const string CascadeJson = """
        {"structure_id":"6f1c2a5e-0000-4000-8000-000000000001","role":"SLAVE","partner_loop_id":"TIC-1",
         "state_segments":[{"from_ms":1,"to_ms":2,"state":"CLOSED"}],"state_segments_truncated":false}
        """;

    [Fact]
    public void A_window_of_a_cascade_member_shows_its_partner_structure_and_states()
    {
        var end = B.AddHours(12);
        var own = new CascadeWindowRow("FIC-1", B, end, "NO_CALL", CascadeJson, "CAS", 0.97);
        var partner = new CascadeWindowRow("TIC-1", B, end, "EXCLUDED_WAITING_FOR_SLAVE", """{"own_exclusion":"WAITING_FOR_SLAVE"}""", null, null);
        var view = CascadeWindowView.Build("fic-1", "12h", end, own, new[] { Structure }, id => id == "TIC-1" ? partner : null, _ => "Reactor T");
        view.Keys.Should().Equal("loopId", "windowKind", "windowStart", "windowEnd", "reason", "role", "structure", "partner", "cascade",
            "stateSegments", "stateSegmentsTruncated", "normalMode", "normalModePct");
        (view["loopId"], view["reason"], view["role"], view["stateSegmentsTruncated"]).Should().Be(("FIC-1", null, "SLAVE", false));
        var p = (Dictionary<string, object?>)view["partner"]!;
        (p["loopId"], p["diagnosis"], p["ownExclusion"], p["displayName"]).Should().Be(("TIC-1", "EXCLUDED_WAITING_FOR_SLAVE", "WAITING_FOR_SLAVE", "Reactor T"));
        ((JsonElement)view["stateSegments"]!).GetArrayLength().Should().Be(1);
        var s = (Dictionary<string, object?>)view["structure"]!;
        (s["structureId"], s["name"], ((System.Collections.IList)s["members"]!).Count).Should().Be((Sid, "TIC-1 / FIC-1", 2));
    }

    [Fact]
    public void A_window_says_why_it_has_no_pair_view()
    {
        var end = B.AddHours(12);
        Func<string, CascadeWindowRow?> none = _ => null;
        var standalone = CascadeWindowView.Build("FIC-9", "12h", end, new CascadeWindowRow("FIC-9", B, end, "NO_CALL", null, null, null),
            Array.Empty<CascadeWindowStructure>(), none, _ => null);
        (standalone["reason"], standalone["structure"], standalone["partner"], standalone["cascade"]).Should().Be(("NOT_A_CASCADE_MEMBER", null, null, null));
        CascadeWindowView.Build("FIC-1", "12h", end, null, new[] { Structure }, none, _ => null)["reason"].Should().Be("NO_WINDOW");
        var old = CascadeWindowView.Build("FIC-1", "12h", end, new CascadeWindowRow("FIC-1", B, end, "NO_CALL", null, null, null),
            new[] { Structure }, none, _ => null);
        (old["reason"], ((Dictionary<string, object?>)old["partner"]!)["loopId"]).Should().Be(("NO_PAIR_RESULT", "TIC-1"));
        CascadeWindowView.StructureAt(new[] { Structure }, B, null).Should().BeNull("not yet in force at the window's last instant");
    }

    // ---------------------------------------------------------------- schema (CHG-341 / CHG-343)
    [Fact]
    public void Every_schema_path_declares_the_same_phase_4_columns()
    {
        var columns = new[] { "cascade_measured", "cascade_open", "cascade_structure_id", "cascade_role", "structure_id", "pair_cause",
            "cause_loop_id", "affected_loop_ids", "partner_loop_id", "idx_cplm_event_frames_affected" };
        foreach (var file in new[]
                 {
                     PlainCplmDb.RepoFile("database", "scripts", "78_cplm_loop_types_phase4.sql"),
                     PlainCplmDb.RepoFile("scripts", "cpm-30-loop-types-phase4.sql"),
                     PlainCplmDb.RepoFile("scripts", "cpm-30-loop-types-phase4.rollback.sql"),
                     PlainCplmDb.RepoFile("migration", "schema", "03-traverse_cplm.sql"),
                 })
        {
            var sql = File.ReadAllText(file);
            foreach (var c in columns) sql.Should().Contain(c, $"{Path.GetFileName(file)} has {c}");
        }
        var heal = File.ReadAllText(PlainCplmDb.RepoFile("src", "services", "cplm-api", "BackgroundServices", "CplmEventFrameService.Schema.cs"));
        foreach (var c in columns.Skip(4)) heal.Should().Contain(c, "cplm-api self-heals the event-frame columns");
    }
}
