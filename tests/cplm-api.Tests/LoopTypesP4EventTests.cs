// Loop types Phase 4 (CHG-343 pair events, CHG-350 exports): the episode lifecycle stamps a cascade pair problem on the episode
// of the loop the engine counted it on and closes the affected loop's own episode; the event rows carry `pair`; the gate
// matrix carries `cascade` / normalMode. A standalone verdict and a standalone row are exactly as before.
using System.Dynamic;
using System.Text.Json;
using FluentAssertions;
using Traverse.CplmApi.Data;
using Traverse.CplmApi.Services;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class LoopTypesP4EventTests
{
    private static readonly DateTime T0 = new(2026, 12, 18, 0, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Sid = Guid.Parse("6f1c2a5e-0000-4000-8000-000000000001");
    private static readonly PairStamp Stamp = new(Sid, "SLAVE_VALVE", "FIC-1", "TIC-1", "TIC-1");

    private static GateVerdict V(string diagnosis, int hour, PairStamp? pair = null, string severity = "HIGH") =>
        new("FIC-1", "12h", diagnosis, 0.8, severity, T0.AddHours(hour - 12), T0.AddHours(hour), 12 * 3_600_000L, 21600, 1, "3", "2",
            Pair: pair);

    private static FrameState Open(PairStamp? pair = null) =>
        new("FINAL_ELEMENT_NONLINEARITY", T0, null, "SUSPECTED_FINAL_ELEMENT_NONLINEARITY", 0.8, "SUSPECTED_FINAL_ELEMENT_NONLINEARITY",
            0.8, "HIGH", 1, "OBSERVED", "OPEN", 12 * 3_600_000L, T0, 1, Pair: pair);

    // ---------------------------------------------------------------- lifecycle
    [Fact]
    public void Counted_on_partner_keeps_an_open_episode_open_linked_and_is_ignored_without_one()
    {
        EventFrameLifecycle.Classify("EXCLUDED_COUNTED_ON_PARTNER").Should().Be(ResultClass.CountedOnPartner);
        EventFrameLifecycle.Classify("EXCLUDED_WAITING_FOR_SLAVE").Should().Be(ResultClass.Unobservable, "the other role exclusions stay unjudged");
        EventFrameLifecycle.Apply(null, V("EXCLUDED_COUNTED_ON_PARTNER", 1)).Kind.Should().Be(TransitionKind.Ignore);
        // CHG-422 (R02 16, #50): a competing finding on the partner does not prove this loop recovered
        var t = EventFrameLifecycle.Apply(Open(), V("EXCLUDED_COUNTED_ON_PARTNER", 1) with { CountedOnLoopId = "TIC-1" });
        t.Kind.Should().Be(TransitionKind.Observe);
        t.Reason.Should().Be("LINKED_TO_PARTNER");
        (t.Frame!.ConditionState, t.Frame.CloseReason, t.Frame.ClosedAt, t.Frame.LinkedLoopId)
            .Should().Be(("OPEN", (string?)null, (DateTime?)null, "TIC-1"));
    }

    [Fact]
    public void A_pair_problem_verdict_stamps_the_episode_it_opens_or_extends()
    {
        EventFrameLifecycle.Apply(null, V("SUSPECTED_FINAL_ELEMENT_NONLINEARITY", 1, Stamp)).Frame!.Pair.Should().Be(Stamp);
        var extended = EventFrameLifecycle.Apply(Open(), V("CONFIRMED_FINAL_ELEMENT_NONLINEARITY", 1, Stamp));
        extended.Frame!.Pair.Should().Be(Stamp);
        EventFrameLifecycle.Apply(Open(Stamp), V("SUSPECTED_FINAL_ELEMENT_NONLINEARITY", 1)).Frame!.Pair
            .Should().Be(Stamp, "a later verdict without the pair keeps the stamp");
        var candidate = EventFrameLifecycle.Apply(Open(Stamp), V("SUSPECTED_OSCILLATION", 1, Stamp with { Cause = "SLAVE_CYCLES" }));
        (candidate.Reason, candidate.Frame!.Pair).Should().Be(("FAMILY_CANDIDATE", Stamp), "a family not yet believed changes nothing");
    }

    [Fact]
    public void Standalone_transitions_are_unchanged_and_carry_no_pair()
    {
        foreach (var (open, diagnosis, kind) in new (FrameState?, string, TransitionKind)[]
                 {
                     (null, "SUSPECTED_FINAL_ELEMENT_NONLINEARITY", TransitionKind.Open),
                     (Open(), "CONFIRMED_FINAL_ELEMENT_NONLINEARITY", TransitionKind.Extend),
                     (Open(), "EXCLUDED_MODE", TransitionKind.MarkUnobservable),
                     (Open(), "NO_CALL", TransitionKind.Observe),   // CHG-422 (T44): a valve without movement stays open
                     (null, "NO_CALL", TransitionKind.Ignore),
                 })
        {
            var t = EventFrameLifecycle.Apply(open, V(diagnosis, 13));
            t.Kind.Should().Be(kind, diagnosis);
            t.Frame?.Pair.Should().BeNull(diagnosis);
        }
    }

    // ---------------------------------------------------------------- PairStamp
    private static JsonElement Cascade(string counted, bool problem = true, string sid = "6f1c2a5e-0000-4000-8000-000000000001") =>
        JsonDocument.Parse($$"""
            {"structure_id":"{{sid}}","role":"SLAVE","partner_loop_id":"TIC-1","problem_exists":{{(problem ? "true" : "false")}},
             "cause":"SLAVE_VALVE","cause_loop_id":"FIC-1","affected_loop_id":"TIC-1","counted_on_loop_id":"{{counted}}"}
            """).RootElement;

    [Fact]
    public void A_stamp_comes_only_from_a_pair_problem_counted_on_this_loop()
    {
        PairStamp.FromCascade(Cascade("FIC-1"), "fic-1").Should().Be(Stamp with { PartnerLoopId = "TIC-1" });
        PairStamp.FromCascade(Cascade("TIC-1"), "FIC-1").Should().BeNull("counted on the partner");
        PairStamp.FromCascade(Cascade("FIC-1", problem: false), "FIC-1").Should().BeNull("no pair problem");
        PairStamp.FromCascade(Cascade("FIC-1", sid: "not-a-guid"), "FIC-1").Should().BeNull();
        PairStamp.FromCascade(JsonDocument.Parse("null").RootElement, "FIC-1").Should().BeNull();
        Stamp.AffectedLoopIds.Should().Equal("TIC-1");
        (Stamp with { AffectedLoopId = null }).AffectedLoopIds.Should().BeNull();
        PairStamp.FromColumns(Sid, "SLAVE_VALVE", "FIC-1", new[] { "TIC-1" }, "TIC-1").Should().Be(Stamp);
        PairStamp.FromColumns(null, "x", "y", new[] { "z" }, "w").Should().BeNull("every standalone episode");
    }

    // ---------------------------------------------------------------- event rows
    private static IDictionary<string, object> EventRow(string loopId, Guid? structureId)
    {
        IDictionary<string, object> r = new ExpandoObject()!;
        r["id"] = 7L;
        r["loop_id"] = loopId;
        r["family"] = "FINAL_ELEMENT_NONLINEARITY";
        r["closed_at"] = null!;
        r["pair_structure_id"] = structureId!;
        r["pair_cause"] = structureId is null ? null! : "SLAVE_VALVE";
        r["pair_cause_loop_id"] = structureId is null ? null! : "FIC-1";
        r["pair_affected_loop_ids"] = structureId is null ? null! : new[] { "TIC-1" };
        r["pair_partner_loop_id"] = structureId is null ? null! : "TIC-1";
        return r;
    }

    [Fact]
    public void A_standalone_event_row_keeps_its_keys_order_and_values()
    {
        var shaped = EventPairRows.Shape(EventRow("FIC-9", null), "FIC-9");
        shaped.Keys.Should().Equal("id", "loop_id", "family", "closed_at");
        JsonSerializer.Serialize(shaped, LoopTypesP4KpiTests.Api).Should().Be("""{"id":7,"loop_id":"FIC-9","family":"FINAL_ELEMENT_NONLINEARITY","closed_at":null}""");
    }

    [Fact]
    public void A_pair_event_row_says_which_side_of_the_pair_the_list_is_for()
    {
        var own = EventPairRows.Shape(EventRow("FIC-1", Sid), "fic-1");
        var pair = (Dictionary<string, object?>)own["pair"]!;
        pair.Keys.Should().Equal("structureId", "cause", "causeLoopId", "affectedLoopIds", "partnerLoopId", "thisLoopRole");
        (pair["structureId"], pair["cause"], pair["thisLoopRole"]).Should().Be((Sid, "SLAVE_VALVE", "CAUSE"));
        ((string[])pair["affectedLoopIds"]!).Should().Equal("TIC-1");
        ((Dictionary<string, object?>)EventPairRows.Shape(EventRow("FIC-1", Sid), "TIC-1")["pair"]!)["thisLoopRole"].Should().Be("AFFECTED");
        ((Dictionary<string, object?>)EventPairRows.Shape(EventRow("FIC-1", Sid), null)["pair"]!)["thisLoopRole"].Should().Be("CAUSE");
        own.Keys.Should().Equal("id", "loop_id", "family", "closed_at", "pair");
    }

    [Fact]
    public void The_affected_loop_filter_matches_the_asked_and_the_registered_spelling()
    {
        var sql = EventPairRows.AffectedBy("e.");
        sql.Should().Contain("e.affected_loop_ids && ARRAY(SELECT @loopId::text UNION SELECT lr.loop_id::text FROM cpm.loop_registry lr");
        EventPageSql.Scope.Should().Contain("OR " + EventPairRows.AffectedBy("e."));
        EventPageSql.Columns.Should().EndWith(EventPairRows.Columns);
    }

    // ---------------------------------------------------------------- gate matrix (CHG-350)
    private static dynamic GateRow(string payload)
    {
        dynamic r = new ExpandoObject();
        r.loop_id = "FIC-1";
        r.window_kind = "12h";
        r.window_start = T0.AddHours(-12);
        r.window_end = T0;
        r.sample_count = 8640;
        r.diagnosis = "NO_CALL";
        r.severity = null;
        r.confidence = 0.2;
        r.payload = payload;
        r.created_at = T0.AddMinutes(1);
        return r;
    }

    private const string Plain = """{"loop_id":"FIC-1","gates":{"G0":"PASS"},"observability_flags":[]}""";

    [Fact]
    public void A_standalone_window_has_no_cascade_or_normal_mode_key()
    {
        Dictionary<string, object?> full = GateMatrixProjection.Build(GateRow(Plain));
        Dictionary<string, object?> summary = GateMatrixProjection.Summary(GateRow(Plain));
        foreach (var key in GateMatrixCascade.Keys)
        {
            full.Should().NotContainKey(key);
            summary.Should().NotContainKey(key);
        }
    }

    [Fact]
    public void A_cascade_members_window_carries_its_role_partner_and_normal_mode()
    {
        var payload = """
            {"loop_id":"FIC-1","gates":{"G0":"PASS"},"normal_mode":"CAS","normal_mode_pct":0.93,
             "cascade":{"structure_id":"6f1c2a5e-0000-4000-8000-000000000001","role":"SLAVE","partner_loop_id":"TIC-1",
                        "dominant_state":"CLOSED","state_shares":{"CLOSED":0.9,"UNKNOWN":0.05},"cause":"NO_PAIR_PROBLEM",
                        "counted_on_loop_id":null,"own_exclusion":null,"state_segments":[{"from_ms":1,"to_ms":2,"state":"CLOSED"}]}}
            """;
        Dictionary<string, object?> full = GateMatrixProjection.Build(GateRow(payload));
        var cascade = (System.Text.Json.JsonElement)full["cascade"]!;
        (cascade.GetProperty("role").GetString(), cascade.GetProperty("partner_loop_id").GetString())
            .Should().Be(("SLAVE", "TIC-1"), "the matrix serves the cascade object as stored (CHG-330/350)");
        cascade.GetProperty("state_shares").GetProperty("CLOSED").GetDouble().Should().Be(0.9);
        (full["normalMode"], full["normalModePct"]).Should().Be(("CAS", 0.93));
        Dictionary<string, object?> summary = GateMatrixProjection.Summary(GateRow(payload));
        var compact = (Dictionary<string, object?>)summary["cascade"]!;
        (compact["role"], compact["partner_loop_id"], compact["closed_share"]).Should().Be(("SLAVE", "TIC-1", 0.9));
        summary["normalMode"].Should().Be("CAS");

        Dictionary<string, object?> nullPct = GateMatrixProjection.Build(GateRow("""{"loop_id":"FIC-1","normal_mode":"AUT","normal_mode_pct":null}"""));
        nullPct.Should().ContainKey("normalModePct").WhoseValue.Should().BeNull("declared but not measured");
        nullPct.Should().NotContainKey("cascade");
    }
}
