// SME review R02, workstream D (CHG-420 M5 required duty / closed-when-required, CHG-422 M7 episodes, CHG-425 L6 stable
// episodes): the acceptance tests T34 / E15, T37, T41, T43, T44 and the episode identity under a duplicate / re-fired window.
using System.Text.Json;
using FluentAssertions;
using Traverse.CplmApi.BackgroundServices;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Kpi;
using Traverse.CplmApi.Services.Structures;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class R02WorkstreamDTests
{
    private static readonly DateTime T0 = new(2026, 12, 19, 0, 0, 0, DateTimeKind.Utc);
    private const string Valve = EventFrameLifecycle.ValveFamily;

    private static GateVerdict V(string diagnosis, int hour, double? travel = 10.0, IReadOnlyList<string>? disq = null,
        string? countedOn = null, long supportMs = 12 * 3_600_000L) =>
        new("FIC-1", "12h", diagnosis, 0.8, "HIGH", T0.AddHours(hour - 12), T0.AddHours(hour), supportMs, 21600, 1, "3", "2",
            OpTravel: travel, CountedOnLoopId: countedOn, Disqualifiers: disq);

    private static FrameState Open(string family = Valve) =>
        new(family, T0, null, "SUSPECTED_" + family, 0.8, "SUSPECTED_" + family, 0.8, "HIGH", 1, "OBSERVED", "OPEN",
            12 * 3_600_000L, T0, 1);

    // ---------------------------------------------------------------- M7 episodes
    [Fact]
    public void T37_an_unavailable_evaluation_keeps_the_episode_open()
    {
        foreach (var d in new[] { "EXCLUDED_DATA_QUALITY", "INSUFFICIENT_DATA", "EXCLUDED_MODE", "EXCLUDED_INSTRUMENT_HEALTH" })
        {
            var t = EventFrameLifecycle.Apply(Open(), V(d, 24, travel: null));
            t.Kind.Should().Be(TransitionKind.MarkUnobservable, d);
            (t.Frame!.ClosedAt, t.Frame.ConditionState, t.Frame.AvailabilityState).Should().Be(((DateTime?)null, "OPEN", "UNOBSERVABLE"), d);
        }
    }

    [Fact]
    public void T44_a_valve_episode_without_movement_stays_open_and_closes_once_the_valve_moves()
    {
        foreach (var travel in new double?[] { null, 0.0, 1.9 })
        {
            var t = EventFrameLifecycle.Apply(Open(), V("NO_CALL", 24, travel));
            (t.Kind, t.Reason, t.Frame!.ClosedAt).Should().Be((TransitionKind.Observe, "CLEAR_NO_EXCITATION", (DateTime?)null), $"travel {travel}");
        }
        var moved = EventFrameLifecycle.Apply(Open(), V("NO_CALL", 24, EventFrameLifecycle.ValveRecoveryMinTravelPp));
        (moved.Kind, moved.Frame!.CloseReason).Should().Be((TransitionKind.Close, "RECOVERED"));
        EventFrameLifecycle.Apply(Open("OSCILLATION"), V("NO_CALL", 24, travel: null)).Kind
            .Should().Be(TransitionKind.Close, "only a valve recovery needs movement");
    }

    /// <summary>CHG-457: at its limit the engine does not judge oscillation or effort, so the window is no recovery either.</summary>
    [Fact]
    public void A_valve_at_its_limit_does_not_close_an_oscillation_or_effort_episode()
    {
        var atLimit = new[] { "oscillation:AT_LIMIT", "effort:AT_LIMIT", "oscillation:FAMILY_DISQUALIFIED" };
        foreach (var family in new[] { "OSCILLATION", "EXCESSIVE_EFFORT" })
        {
            var t = EventFrameLifecycle.Apply(Open(family), V("INSUFFICIENT_EVIDENCE", 24, disq: atLimit));
            (t.Kind, t.Reason, t.Frame!.ClosedAt).Should().Be((TransitionKind.Observe, "CLEAR_AT_LIMIT", (DateTime?)null), family);
            EventFrameLifecycle.Apply(Open(family), V("INSUFFICIENT_EVIDENCE", 24, disq: new[] { "oscillation:FAMILY_DISQUALIFIED" })).Kind
                .Should().Be(TransitionKind.Close, family);
        }
        EventFrameLifecycle.Apply(Open(), V("INSUFFICIENT_EVIDENCE", 24, disq: atLimit.Append("stiction:AT_LIMIT").ToArray())).Reason
            .Should().Be("CLEAR_AT_LIMIT", "a sticking valve is read from its oscillation: not judged at the limit either");
    }

    [Fact]
    public void T41_a_genuine_recovery_closes_once_and_a_repeated_clear_window_changes_nothing()
    {
        var first = EventFrameLifecycle.Apply(Open(), V("NO_CALL", 24));
        (first.Kind, first.Frame!.CloseReason, first.Frame.ClosedAt).Should().Be((TransitionKind.Close, "RECOVERED", (DateTime?)T0.AddHours(24)));
        EventFrameLifecycle.Apply(null, V("NO_CALL", 24)).Kind.Should().Be(TransitionKind.Ignore, "nothing open: no second close");
        EventFrameLifecycle.Apply(null, V("NO_CALL", 36)).Kind.Should().Be(TransitionKind.Ignore);
    }

    [Fact]
    public void Partner_link_keeps_the_episode_open_and_its_own_finding_again_clears_the_link()
    {
        var linked = EventFrameLifecycle.Apply(Open(), V("EXCLUDED_COUNTED_ON_PARTNER", 24, countedOn: "TIC-1"));
        (linked.Kind, linked.Reason, linked.Frame!.LinkedLoopId, linked.Frame.ClosedAt)
            .Should().Be((TransitionKind.Observe, "LINKED_TO_PARTNER", "TIC-1", (DateTime?)null));
        var back = EventFrameLifecycle.Apply(linked.Frame, V("CONFIRMED_" + Valve, 36));
        (back.Kind, back.Frame!.LinkedLoopId, back.Frame.WindowCount).Should().Be((TransitionKind.Extend, (string?)null, 2));
    }

    [Fact]
    public void T43_a_disproved_claim_closes_as_diagnosis_corrected_not_recovered()
    {
        var split = EventFrameLifecycle.Apply(Open(), V("NO_CALL", 24, travel: null, disq: new[] { "stiction:CORRECTED_SPLIT_GAP" }));
        (split.Kind, split.Reason, split.Frame!.CloseReason).Should().Be((TransitionKind.Close, "DIAGNOSIS_CORRECTED", "DIAGNOSIS_CORRECTED"));
        var role = EventFrameLifecycle.Apply(Open(), V("EXCLUDED_ROLE", 24, disq: new[] { "geometry:NOT_APPLICABLE_FOR_ROLE" }));
        role.Frame!.CloseReason.Should().Be("DIAGNOSIS_CORRECTED");
        // a different believed family in the same window opens at once
        var other = EventFrameLifecycle.Apply(Open(), V("SUSPECTED_OSCILLATION", 24, disq: new[] { "stiction:NOT_APPLICABLE_FOR_ROLE" }));
        (other.Kind, other.Closed!.CloseReason, other.Frame!.Family).Should().Be((TransitionKind.CloseAndOpen, "DIAGNOSIS_CORRECTED", "OSCILLATION"));
        // a mask or a missing input only makes the window unjudgeable; another family's disqualifier is not this claim's
        EventFrameLifecycle.Apply(Open(), V("EXCLUDED_ROLE", 24, disq: new[] { "stiction:ROLE_MASK_MASTER" })).Kind
            .Should().Be(TransitionKind.MarkUnobservable);
        EventFrameLifecycle.Apply(Open(), V("NO_CALL", 24, travel: null, disq: new[] { "oscillation:NOT_APPLICABLE_FOR_ROLE" })).Reason
            .Should().Be("CLEAR_NO_EXCITATION");
        EventFrameLifecycle.Apply(Open(), V("CONFIRMED_" + Valve, 24, disq: new[] { "stiction:NOT_APPLICABLE_FOR_ROLE" })).Kind
            .Should().Be(TransitionKind.Extend, "the engine still believes the claim (geometry alone carried it)");
    }

    [Fact]
    public void A_replaced_device_ends_applicability_with_its_own_reason()
    {
        var t = EventFrameLifecycle.EndApplicability(Open(), T0.AddHours(30), EventFrameLifecycle.DeviceReplacedReason);
        (t.Kind, t.Frame!.CloseReason, t.Frame.ClosedAt, t.Frame.ConditionState)
            .Should().Be((TransitionKind.Close, "DEVICE_REPLACED", (DateTime?)T0.AddHours(30), "CLOSED"));
        EpisodeApplicability.EndsValveEpisodes("OP", "PRIMARY").Should().BeTrue();
        EpisodeApplicability.EndsValveEpisodes("VP", "PRIMARY").Should().BeTrue();
        EpisodeApplicability.EndsValveEpisodes("PV", "VALVE_POSITIONER").Should().BeTrue();
        EpisodeApplicability.EndsValveEpisodes("PV", "PRIMARY").Should().BeFalse("a transmitter swap does not end a valve finding");
    }

    // ---------------------------------------------------------------- L6 stable episodes
    [Fact]
    public void L6_a_duplicate_or_refired_window_after_a_close_opens_no_second_episode()
    {
        var closedAt = T0.AddHours(24);
        EventFrameLifecycle.Apply(null, V("CONFIRMED_" + Valve, 24), 3, closedAt).Reason.Should().Be("STALE_WINDOW");
        EventFrameLifecycle.Apply(null, V("CONFIRMED_" + Valve, 20), 3, closedAt).Kind.Should().Be(TransitionKind.Ignore);
        EventFrameLifecycle.Apply(null, V("CONFIRMED_" + Valve, 36), 3, closedAt).Kind.Should().Be(TransitionKind.Open, "a newer window");
        // the same verdict applied twice to the open episode extends it the same way: one episode, counted per delivery as before
        var once = EventFrameLifecycle.Apply(Open(), V("CONFIRMED_" + Valve, 24)).Frame!;
        EventFrameLifecycle.Apply(Open(), V("CONFIRMED_" + Valve, 24)).Frame.Should().Be(once);
    }

    // ---------------------------------------------------------------- service parsing
    [Fact]
    public void The_verdict_carries_travel_partner_and_disqualifiers_and_the_rebuild_projects_them()
    {
        var json = """
            {"loop_id":"FIC-1","window_kind":"12h","diagnosis":"EXCLUDED_COUNTED_ON_PARTNER","confidence":0.5,
             "windowStartMs":1766102400000,"windowEndMs":1766145600000,"op_travel":3.5,
             "family_disqualifiers":["stiction:ROLE_MASK_SLAVE"],
             "cascade":{"structure_id":"6f1c2a5e-0000-4000-8000-000000000001","role":"SLAVE","counted_on_loop_id":"TIC-1"}}
            """;
        var v = CplmEventFrameService.ToVerdict(JsonDocument.Parse(json).RootElement)!;
        (v.OpTravel, v.CountedOnLoopId, v.Disqualifiers!.Single()).Should().Be((3.5, "TIC-1", "stiction:ROLE_MASK_SLAVE"));
        var none = CplmEventFrameService.ToVerdict(JsonDocument.Parse("""{"loop_id":"FIC-1","op_travel":null}""").RootElement)!;
        (none.OpTravel, none.CountedOnLoopId, none.Disqualifiers).Should().Be(((double?)null, (string?)null, (IReadOnlyList<string>?)null));
        CplmEventFrameService.VerdictKeys.Should().Contain(new[] { "op_travel", "family_disqualifiers", "cascade" });
    }

    [Fact]
    public void An_event_row_names_the_linked_partner_only_when_there_is_one()
    {
        IDictionary<string, object> Row(string? linked)
        {
            IDictionary<string, object> r = new System.Dynamic.ExpandoObject()!;
            r["id"] = 7L; r["loop_id"] = "FIC-1"; r["closed_at"] = null!;
            r["pair_structure_id"] = null!; r["pair_linked_loop_id"] = linked!;
            return r;
        }
        Traverse.CplmApi.Data.EventPairRows.Shape(Row(null), null).Keys.Should().Equal("id", "loop_id", "closed_at");
        var linked = Traverse.CplmApi.Data.EventPairRows.Shape(Row("TIC-1"), null);
        (linked.Keys.Last(), linked["linkedLoopId"]).Should().Be(("linkedLoopId", (object?)"TIC-1"));
        Traverse.CplmApi.Data.EventPairRows.Columns.Should().Contain("e.linked_loop_id AS pair_linked_loop_id");
    }

    // ---------------------------------------------------------------- M5 required duty / closed-when-required
    private static readonly KpiThresholds T = new();
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

    private static KpiLoopRow Row(string? mode, KpiNormalModeDetail? detail, KpiCascade? cascade = null, double auto = 1.0) => new()
    {
        LoopId = "FIC-1", Diagnosis = "NO_CALL", WindowEnd = Now.AddMinutes(-10), AutoPct = auto, ManualPct = 0.0, SaturationPct = 0.0,
        Completeness = 1.0, BadQualityPct = 0.0, Confidence = 0.9, G3Status = "PASS", G4Status = "PASS",
        NormalMode = mode, NormalModePct = detail?.KnownPct, NormalModeDetail = detail, Cascade = cascade,
    };

    private static KpiNormalModeDetail Detail(string? duty, double? requiredPct, double known = 0.4, double unknown = 0.0) => new()
    {
        Basis = "SAMPLES", KnownPct = known, UnknownPct = unknown, RequiredDuty = duty, RequiredPct = requiredPct,
        RequiredUnknownPct = duty is null ? null : unknown,
        Residence = new Dictionary<string, double> { ["CAS"] = known, ["AUT"] = 1 - known },
    };

    [Fact]
    public void T34_E15_an_approved_direct_startup_is_not_counted_against_the_normal_mode()
    {
        // E15: 20 min AUT (approved start-up exception) + 40 min CAS: 40/60 known-time share, 100 % when required
        var l = FleetKpiClassifier.Classify(Row("CAS", Detail("EXCEPT_MODES", 1.0, known: 40.0 / 60)), T, Now);
        (l.NormalModeMeasured, l.InNormalMode).Should().Be((true, true));
        FleetKpiClassifier.ModePct(l.Row).Should().Be(1.0);
    }

    [Fact]
    public void Without_a_declared_duty_there_is_no_compliance_verdict_and_the_known_time_is_shown()
    {
        var row = Row("CAS", Detail(null, null, known: 0.2));
        FleetKpiClassifier.DutyPending(row).Should().BeTrue();
        FleetKpiClassifier.ModePct(row).Should().BeNull("unavailable, never 0 or 100 %");
        var l = FleetKpiClassifier.Classify(row, T, Now);
        l.NormalModeMeasured.Should().BeFalse();
        var deciding = JsonSerializer.SerializeToElement(FleetKpiRows.Row(l, "normal-mode", T), LoopTypesP4KpiTests.Api).GetProperty("deciding");
        (deciding.GetProperty("value").GetDouble(), deciding.GetProperty("measured").GetBoolean()).Should().Be((0.2, false));
        deciding.GetProperty("label").GetString().Should().Contain("no required duty declared");
        var keys = JsonSerializer.SerializeToElement(FleetKpiRows.Row(l, "all", T), LoopTypesP4KpiTests.Api);
        keys.GetProperty("normalModeDetail").GetProperty("residence").GetProperty("CAS").GetDouble().Should().Be(0.2);
    }

    [Fact]
    public void No_required_known_time_is_unavailable_not_zero()
    {
        var row = Row("CAS", Detail("ALWAYS", null, known: 0.0, unknown: 1.0));
        FleetKpiClassifier.ModePct(row).Should().BeNull();
        FleetKpiClassifier.Classify(row, T, Now).NormalModeMeasured.Should().BeFalse();
    }

    [Fact]
    public void Cascade_open_is_judged_only_against_a_declared_duty()
    {
        var pair = new KpiCascade { StructureId = "s", Role = "SLAVE", ClosedShare = 0.3, UnknownShare = 0.4 };
        FleetKpiCascade.ClosedWhenRequired(Row(null, null, pair)).Should().BeNull("no duty: the known state time, no verdict");
        FleetKpiCascade.ClosedWhenRequired(Row(null, Detail("ALWAYS", null), pair)).Should().BeApproximately(0.5, 1e-12, "0.3 of 0.6 known");
        FleetKpiCascade.ClosedWhenRequired(Row("CAS", Detail("EXCEPT_MODES", 0.9), pair)).Should().Be(0.9, "the engine's duty share");
        var p = FleetKpiCascade.Pair(Row(null, null, pair));
        JsonSerializer.SerializeToElement(p, LoopTypesP4KpiTests.Api).TryGetProperty("closedWhenRequired", out _).Should().BeFalse();
    }

    [Fact]
    public void The_detail_parses_the_engine_object_and_a_missing_one_is_null()
    {
        var d = KpiNormalModeDetail.Parse("""
            {"basis":"TIME","known_pct":0.5,"unknown_pct":0.1,"residence":{"CAS":0.45,"UNKNOWN":0.1},
             "required_duty":"ALWAYS","required_pct":0.6,"required_unknown_pct":0.1}
            """)!;
        (d.Basis, d.KnownPct, d.RequiredDuty, d.RequiredPct, d.RequiredUnknownPct, d.DutyDeclared, d.Residence!["UNKNOWN"])
            .Should().Be(("TIME", 0.5, "ALWAYS", 0.6, 0.1, true, 0.1));
        KpiNormalModeDetail.Parse(null).Should().BeNull();
        KpiNormalModeDetail.Parse("""{"known_pct":null,"required_duty":null}""")!.DutyDeclared.Should().BeFalse();
    }

    [Fact]
    public void The_duty_declaration_validates_and_rides_the_structure_value_only_when_declared()
    {
        RequiredDuties.ToJson(new RequiredDutyRequest("always", null)).Should().Be("""{"kind":"ALWAYS"}""");
        RequiredDuties.ToJson(new RequiredDutyRequest("EXCEPT_MODES", new[] { "aut", "AUT" })).Should().Be("""{"kind":"EXCEPT_MODES","exceptModes":["AUT"]}""");
        RequiredDuties.ToJson(new RequiredDutyRequest("", null)).Should().BeNull();
        FluentActions.Invoking(() => RequiredDuties.ToJson(new RequiredDutyRequest("EXCEPT_MODES", null))).Should().Throw<StructureValidationException>();
        FluentActions.Invoking(() => RequiredDuties.ToJson(new RequiredDutyRequest("ALWAYS", new[] { "AUT" }))).Should().Throw<StructureValidationException>();
        FluentActions.Invoking(() => RequiredDuties.ToJson(new RequiredDutyRequest("EXCEPT_MODES", new[] { "XYZ" }))).Should().Throw<StructureValidationException>();
        FluentActions.Invoking(() => RequiredDuties.ToJson(new RequiredDutyRequest("SOMETIMES", null))).Should().Throw<StructureValidationException>();
        RequiredDuties.View("FIC-1", """{"kind":"EXCEPT_MODES","exceptModes":["AUT"]}""").Should()
            .BeEquivalentTo(new RequiredDutyView("FIC-1", "EXCEPT_MODES", new[] { "AUT" }));
        RequiredDuties.View("FIC-1", "not json").Kind.Should().BeNull();

        StructureEnvelope.StructureJson("CAS", null).Should().Be("""{"version":1,"normalMode":"CAS","memberships":[]}""", "as before");
        StructureEnvelope.StructureJson("CAS", null, """{"kind":"ALWAYS"}""")
            .Should().Be("""{"version":1,"normalMode":"CAS","requiredDuty":{"kind":"ALWAYS"},"memberships":[]}""");
    }
}
