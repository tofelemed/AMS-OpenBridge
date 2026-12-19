// Loop types Phase 4 (CHG-340 normal mode by the loop's own mode, CHG-341 Cascade open, CHG-342 one problem per pair): the
// Overview KPIs. Parity first - a loop outside a cascade without a declared normal mode classifies, counts, lists and stores
// exactly as before - then the new rules, and for every new / changed key: the tile count equals its drill-down list.
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Traverse.CplmApi.Services.Kpi;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class LoopTypesP4KpiTests
{
    private static readonly KpiThresholds T = new();
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
    private const string Sid = "6f1c2a5e-0000-4000-8000-000000000001";

    /// <summary>The API's serializer settings (Program.cs): camelCase, nulls left out, enums as strings.</summary>
    internal static readonly JsonSerializerOptions Api = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>CHG-420: a loop with a declared mode or a cascade declares the required duty <paramref name="duty"/> (default
    /// ALWAYS, so the share in the mode is the share when required); null = no duty declared (plant item D10 pending).</summary>
    internal static KpiLoopRow Row(string id, string? diagnosis = "NO_CALL", double? auto = 1.0, string? mode = null,
        double? modePct = null, KpiCascade? cascade = null, string? duty = "ALWAYS") => new()
    {
        LoopId = id, Diagnosis = diagnosis, WindowEnd = Now.AddMinutes(-10), AutoPct = auto, ManualPct = 0.0, SaturationPct = 0.0,
        Completeness = 1.0, BadQualityPct = 0.0, Confidence = 0.9, G3Status = "PASS", G4Status = "PASS",
        NormalMode = mode, NormalModePct = modePct, Cascade = cascade,
        NormalModeDetail = duty is not null && (mode is not null || cascade is not null)
            ? new KpiNormalModeDetail { KnownPct = modePct, RequiredDuty = duty, RequiredPct = modePct }
            : null,
    };

    internal static KpiCascade Pair(string role, string partner, double closed, double unknown = 0.0, string? counted = null,
        string sid = Sid) => new()
    {
        StructureId = sid, Role = role, PartnerLoopId = partner, DominantState = closed >= 0.5 ? "CLOSED" : "OPEN",
        ClosedShare = closed, UnknownShare = unknown, ProblemExists = counted is not null, Cause = counted is null ? "NO_PAIR_PROBLEM" : "SLAVE_VALVE",
        CountedOnLoopId = counted, CauseLoopId = counted, AffectedLoopId = counted is null ? null : partner,
    };

    private static KpiLoop C(KpiLoopRow r) => FleetKpiClassifier.Classify(r, T, Now);

    private static IReadOnlyList<KpiLoop> Scope(params KpiLoopRow[] rows) => FleetKpiCascade.Mark(rows.Select(C).ToList());

    // ---------------------------------------------------------------- parity: standalone loops
    private static readonly KpiLoopRow[] Standalone =
    {
        Row("FIC-1"), Row("FIC-2", "SUSPECTED_OSCILLATION"), Row("FIC-3", "EXCLUDED_MODE", auto: 0.2), Row("FIC-4", "INSUFFICIENT_DATA"),
        Row("FIC-5", "DETECTED_FINAL_ELEMENT_NONLINEARITY"), Row("FIC-6", "NO_CALL", auto: 0.5),
    };

    [Fact]
    public void A_scope_of_standalone_loops_has_no_new_figure_segment_or_rule_text()
    {
        var loops = Scope(Standalone);
        FleetKpiCascade.Mark(loops).Should().BeSameAs(loops, "no cascade member: the list is returned as it is");
        FleetKpiClassifier.Figures(loops, T).Select(f => f.Key).Should().Equal("acceptable", "normal-mode", "manual-mode", "oscillating",
            "valve", "effort", "saturated", "not-assessable", "stale", "never-evaluated");
        FleetKpiClassifier.Figures(loops, T).Single(f => f.Key == "normal-mode").Rule.Should().NotContain("declared");
        FleetKpiBar.Figures(loops, T).Select(f => f.Key).Should().NotContain(FleetKpiBar.CountedKey);
        FleetKpiBar.Figures(loops, T).Sum(f => f.Count).Should().Be(loops.Count);
        loops.Should().OnlyContain(l => !l.CascadeMeasured && !l.CascadeOpen && !l.CascadeCounted);
    }

    [Fact]
    public void A_standalone_drill_down_row_is_the_same_object_with_the_same_keys()
    {
        foreach (var l in Scope(Standalone))
        {
            var row = FleetKpiRows.Row(l, "all", T);
            row.Should().NotBeOfType<Dictionary<string, object?>>("the anonymous row object itself, as before");
            var keys = JsonSerializer.SerializeToElement(row, Api).EnumerateObject().Select(p => p.Name).ToList();
            keys.Should().NotContain("pair");
            keys.Should().StartWith(new[] { "loopId", "rowKey", "state" });
        }
        var deciding = JsonSerializer.SerializeToElement(FleetKpiRows.Row(C(Row("FIC-1", auto: 0.97)), "normal-mode", T), Api).GetProperty("deciding");
        deciding.EnumerateObject().Select(p => p.Name).Should().Equal("label", "value", "threshold", "unit", "comparator", "measured");
        (deciding.GetProperty("label").GetString(), deciding.GetProperty("value").GetDouble(), deciding.GetProperty("comparator").GetString())
            .Should().Be(("Time in AUTO / CASCADE", 0.97, ">="));
    }

    [Fact]
    public void A_standalone_loops_stored_inputs_have_exactly_the_v2_keys()
    {
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var keys = JsonSerializer.SerializeToElement(Row("FIC-1"), web).EnumerateObject().Select(p => p.Name).ToList();
        keys.Should().Equal("loopId", "displayName", "site", "area", "unit", "loopType", "criticality", "windowEnd", "diagnosis",
            "confidence", "autoPct", "manualPct", "saturationPct", "limitSource", "satLimitDwellS", "completeness", "badQualityPct",
            "sampleCount", "expectedSampleCount", "maxGapS", "gate0Reason", "periodStatus", "validatedPeriodS", "acfRegularity",
            "effortRatio", "travelPerDay", "reversalsPerHour", "g14State", "g3Status", "g4Status", "goodErrorPct", "mae", "pvSpan",
            "vpExpectedUnmapped", "lastVerdictWindowEnd", "lastVerdictDiagnosis", "lastStored", "resultAt", "updatingSince");
        var back = JsonSerializer.Deserialize<KpiLoopRow>(JsonSerializer.Serialize(Row("FIC-1"), web), web)!;
        (back.NormalMode, back.NormalModePct, back.Cascade).Should().Be((null, null, null));
    }

    [Fact]
    public void A_cascade_members_stored_inputs_round_trip_its_cascade()
    {
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var row = Row("FIC-1", mode: "CAS", modePct: 0.9, cascade: Pair("SLAVE", "TIC-1", 0.8, 0.1));
        var back = JsonSerializer.Deserialize<KpiLoopRow>(JsonSerializer.Serialize(row, web), web)!;
        back.Cascade.Should().Be(row.Cascade);
        (back.NormalMode, back.NormalModePct).Should().Be(("CAS", 0.9));
        JsonSerializer.Serialize(row, web).Should().NotContain("closedOfKnown").And.NotContain("openShare");
    }

    // ---------------------------------------------------------------- CHG-340
    [Fact]
    public void A_loop_with_a_declared_normal_mode_is_measured_by_its_share_in_that_mode()
    {
        var cas = C(Row("FIC-1", auto: 0.1, mode: "CAS", modePct: 0.97));
        (cas.NormalModeMeasured, cas.InNormalMode).Should().Be((true, true), "AUTO % is not its measure");
        cas.Outcome.Should().Be(KpiOutcome.Acceptable);
        var low = C(Row("FIC-1", auto: 1.0, mode: "CAS", modePct: 0.5));
        (low.NormalModeMeasured, low.InNormalMode).Should().Be((true, false));
        low.LimitedBy.Should().Contain("OUT_OF_MODE");
        FleetKpiClassifier.Matches(low, "out-of-mode").Should().BeTrue();
        var none = C(Row("FIC-1", auto: 1.0, mode: "AUT", modePct: null));
        none.NormalModeMeasured.Should().BeFalse("a declared mode without a share is not measured");
        C(Row("FIC-1", auto: 0.97, mode: "  ", modePct: 0.1)).InNormalMode.Should().BeTrue("a blank mode is no declaration");
    }

    [Fact]
    public void The_drill_down_names_the_declared_mode_and_the_rule_says_so()
    {
        var l = C(Row("FIC-1", mode: "rcas", modePct: 0.5));
        var deciding = JsonSerializer.SerializeToElement(FleetKpiRows.Deciding(l, "out-of-mode", T), Api);
        deciding.GetProperty("label").GetString().Should().Be("Time in normal mode (RCAS) when required");   // CHG-420
        deciding.GetProperty("value").GetDouble().Should().Be(0.5);
        FleetKpiClassifier.Figures(new[] { l }, T).Single(f => f.Key == "normal-mode").Rule.Should().Contain("declared normal mode");
        FleetKpiRows.Order(new[] { C(Row("A", mode: "CAS", modePct: 0.9)), C(Row("B", auto: 0.5)) }, "out-of-mode")
            .Select(x => x.Row.LoopId).Should().Equal("B", "A");
    }

    [Theory]
    [InlineData("EXCLUDED_WAITING_FOR_SLAVE", "WAITING_FOR_SLAVE")]
    [InlineData("EXCLUDED_BYPASSED", "BYPASSED")]
    [InlineData("EXCLUDED_NOT_CONTROLLING", "NOT_CONTROLLING")]
    public void Role_exclusions_are_not_assessable_with_their_own_reason(string diagnosis, string reason)
    {
        var l = C(Row("TIC-1", diagnosis));
        (l.State, l.Reason).Should().Be((KpiState.NotAssessable, reason));
        FleetKpiClassifier.Matches(l, "not-assessable", reason).Should().BeTrue();
    }

    [Fact]
    public void The_rule_version_is_5() => FleetKpiClassifier.RuleVersion.Should().Be(5);   // CHG-420 (4), CHG-419 (5)

    // ---------------------------------------------------------------- CHG-342
    [Fact]
    public void Counted_on_partner_is_assessed_and_never_a_finding_symptom_or_acceptable()
    {
        var l = C(Row("TIC-1", "EXCLUDED_COUNTED_ON_PARTNER", cascade: Pair("MASTER", "FIC-1", 0.99, counted: "FIC-1")));
        (l.State, l.Reason, l.Outcome, l.Family, l.Band).Should().Be((KpiState.Assessed, "COUNTED_ON_PARTNER", KpiOutcome.CountedOnPartner, null, null));
        foreach (var key in new[] { "acceptable", "finding", "symptom", "no-fault-limited", "oscillating", "valve", "effort", "periodic", "not-assessable" })
            FleetKpiClassifier.Matches(l, key).Should().BeFalse(key);
        FleetKpiClassifier.Matches(l, "assessed").Should().BeTrue();
        FleetKpiClassifier.Matches(l, FleetKpiCascade.CountedKey).Should().BeTrue();
        FleetKpiBar.StateOf(l).Should().Be(FleetKpiBar.CountedKey);
    }

    [Fact]
    public void A_pair_problem_counts_once_and_every_new_key_lists_what_its_tile_counts()
    {
        var loops = Scope(
            Row("FIC-1", "SUSPECTED_FINAL_ELEMENT_NONLINEARITY", cascade: Pair("SLAVE", "TIC-1", 0.5, 0.0, counted: "FIC-1")),
            Row("TIC-1", "EXCLUDED_COUNTED_ON_PARTNER", cascade: Pair("MASTER", "FIC-1", 0.5, 0.0, counted: "FIC-1")),
            Row("FIC-2", cascade: Pair("SLAVE", "TIC-2", 0.99, sid: "6f1c2a5e-0000-4000-8000-000000000002")),
            Row("TIC-2", cascade: Pair("MASTER", "FIC-2", 0.99, sid: "6f1c2a5e-0000-4000-8000-000000000002")),
            Row("FIC-3"));
        var figures = FleetKpiClassifier.Figures(loops, T).Concat(FleetKpiBar.Figures(loops, T)).ToList();
        figures.Single(f => f.Key == "valve").Count.Should().Be(1, "the pair's valve problem is counted on the slave only");
        figures.Single(f => f.Key == FleetKpiCascade.CountedKey).Should().Match<KpiFigure>(f => f.Count == 1 && f.Denominator == 5);
        var open = figures.Single(f => f.Key == FleetKpiCascade.OpenKey);
        (open.Label, open.Count, open.Denominator).Should().Be(("Cascade open", 1, 2));
        FleetKpiBar.Figures(loops, T).Sum(f => f.Count).Should().Be(loops.Count, "the bar still sums to the monitored loops");
        foreach (var key in new[] { FleetKpiCascade.CountedKey, FleetKpiCascade.OpenKey, FleetKpiBar.CountedKey, "valve", "assessed", "all" })
        {
            var listed = loops.Where(l => FleetKpiClassifier.Matches(l, key)).ToList();
            listed.Count.Should().Be(figures.FirstOrDefault(f => f.Key == key)?.Count ?? loops.Count(l => FleetKpiClassifier.Matches(l, key)), key);
            FleetKpiRows.Order(listed, FleetKpiBar.RowKey(key)).Count().Should().Be(listed.Count, key);
        }
    }

    // ---------------------------------------------------------------- CHG-341
    [Fact]
    public void Cascade_open_is_measured_on_the_known_time_and_counted_on_the_slave()
    {
        var slave = Row("FIC-1", cascade: Pair("SLAVE", "TIC-1", 0.60, 0.40));      // 0.60 / 0.60 = closed all the known time
        var master = Row("TIC-1", cascade: Pair("MASTER", "FIC-1", 0.10, 0.0));
        var loops = Scope(master, slave);
        loops.Single(l => l.Row.LoopId == "FIC-1").Should().Match<KpiLoop>(l => l.CascadeCounted && l.CascadeMeasured && !l.CascadeOpen);
        loops.Single(l => l.Row.LoopId == "TIC-1").Should().Match<KpiLoop>(l => !l.CascadeCounted && l.CascadeOpen);
        loops.Count(l => FleetKpiClassifier.Matches(l, FleetKpiCascade.OpenKey)).Should().Be(0, "the master's own window does not count");

        var masterOnly = Scope(master);
        masterOnly.Single().CascadeCounted.Should().BeTrue("the slave is not in this scope: the master's row counts it");
        FleetKpiClassifier.Figures(masterOnly, T).Single(f => f.Key == FleetKpiCascade.OpenKey).Count.Should().Be(1);
    }

    [Fact]
    public void Cascade_open_needs_known_time_and_a_fresh_window()
    {
        C(Row("FIC-1", cascade: Pair("SLAVE", "TIC-1", 0.0, 1.0))).CascadeMeasured.Should().BeFalse("nothing known");
        var stale = FleetKpiClassifier.Classify(Row("FIC-1", cascade: Pair("SLAVE", "TIC-1", 0.1)), T, Now.AddHours(3));
        stale.CascadeMeasured.Should().BeFalse();
        C(Row("FIC-1", cascade: Pair("SLAVE", "TIC-1", 0.95))).CascadeOpen.Should().BeFalse("exactly the target is closed");
        C(Row("FIC-1", cascade: Pair("SLAVE", "TIC-1", 0.9499))).CascadeOpen.Should().BeTrue();
        FleetKpiClassifier.Classify(Row("FIC-1", cascade: Pair("SLAVE", "TIC-1", 0.9)), T with { CascadeClosedMin = 0.8 }, Now)
            .CascadeOpen.Should().BeFalse("Cpm:Kpi:CascadeClosedMin");
        var only = Scope(Row("FIC-1", cascade: Pair("SLAVE", "TIC-1", 0.0, 1.0)));
        FleetKpiClassifier.Figures(only, T).Select(f => f.Key).Should().NotContain(FleetKpiCascade.OpenKey, "no measured cascade");
    }

    [Fact]
    public void A_cascade_open_row_decides_by_closed_of_known_and_lists_the_least_closed_first()
    {
        var loops = Scope(Row("FIC-1", cascade: Pair("SLAVE", "TIC-1", 0.4, 0.2)),
            Row("FIC-2", cascade: Pair("SLAVE", "TIC-2", 0.1, 0.0, sid: "6f1c2a5e-0000-4000-8000-000000000002")));
        FleetKpiRows.Order(loops, FleetKpiCascade.OpenKey).Select(l => l.Row.LoopId).Should().Equal("FIC-2", "FIC-1");
        var row = JsonSerializer.SerializeToElement(FleetKpiRows.Row(loops[0], FleetKpiCascade.OpenKey, T), Api);
        var d = row.GetProperty("deciding");
        d.GetProperty("label").GetString().Should().Be("Time closed when required");   // CHG-420: duty ALWAYS = closed of known
        d.GetProperty("value").GetDouble().Should().BeApproximately(0.5, 1e-12);
        (d.GetProperty("threshold").GetDouble(), d.GetProperty("comparator").GetString()).Should().Be((0.95, "<"));
    }

    [Fact]
    public void A_cascade_members_row_is_its_standalone_row_plus_pair()
    {
        var cascade = Pair("MASTER", "FIC-1", 0.7, 0.1, counted: "FIC-1");
        var member = C(Row("TIC-1", "EXCLUDED_COUNTED_ON_PARTNER", mode: "CAS", modePct: 0.8, cascade: cascade, duty: null)) with { CascadeCounted = true };
        var alone = member with { Row = member.Row with { Cascade = null } };
        var withPair = JsonSerializer.SerializeToElement(FleetKpiRows.Row(member, "all", T), Api);
        var without = JsonSerializer.SerializeToElement(FleetKpiRows.Row(alone, "all", T), Api);
        withPair.EnumerateObject().Select(p => p.Name).Should().Equal(without.EnumerateObject().Select(p => p.Name).Append("pair"));
        foreach (var p in without.EnumerateObject()) withPair.GetProperty(p.Name).GetRawText().Should().Be(p.Value.GetRawText(), p.Name);

        var pair = withPair.GetProperty("pair");
        pair.EnumerateObject().Select(p => p.Name).Should().Equal("structureId", "role", "partnerLoopId", "dominantState", "closedShare",
            "openShare", "unknownShare", "closedOfKnown", "problemExists", "cause", "causeLoopId", "affectedLoopId", "countedOnLoopId",
            "countedHere", "ownDiagnosis", "ownExclusion", "normalMode", "normalModePct");
        pair.GetProperty("openShare").GetDouble().Should().BeApproximately(0.2, 1e-12);
        pair.GetProperty("closedOfKnown").GetDouble().Should().BeApproximately(0.7 / 0.9, 1e-12);
        pair.GetProperty("countedHere").GetBoolean().Should().BeFalse();
        pair.GetProperty("normalMode").GetString().Should().Be("CAS");
    }

    [Fact]
    public void The_cascade_object_parses_from_the_payload_and_anything_else_is_no_member()
    {
        var c = FleetKpiCascade.Parse("""
            {"structure_id":"6f1c2a5e-0000-4000-8000-000000000001","role":"SLAVE","partner_loop_id":"TIC-1","master_loop_id":"TIC-1",
             "slave_loop_id":"FIC-1","dominant_state":"CLOSED","state_shares":{"CLOSED":0.8,"OPEN":0.1,"UNKNOWN":0.1},
             "problem_exists":true,"cause":"SLAVE_VALVE","cause_loop_id":"FIC-1","affected_loop_id":"TIC-1","counted_on_loop_id":"FIC-1",
             "own_diagnosis":null,"own_exclusion":null}
            """)!;
        (c.Role, c.ClosedShare, c.UnknownShare, c.ProblemExists, c.CountedOnLoopId).Should().Be(("SLAVE", 0.8, 0.1, true, "FIC-1"));
        FleetKpiCascade.Parse(null).Should().BeNull();
        FleetKpiCascade.Parse("[]").Should().BeNull();
        FleetKpiCascade.Parse("{bad").Should().BeNull();
    }
}
