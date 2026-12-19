// SME review R02, workstream E (CHG-415 L5 "not supported" declarations, CHG-417 cascade link settings end to end, CHG-419
// health-masked windows in the time-share KPIs). Pure, no database.
using System.Text.Json;
using FluentAssertions;
using Traverse.CplmApi.Services.Kpi;
using Traverse.CplmApi.Services.Structures;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class R02WorkstreamETests
{
    private static readonly Guid Sid = Guid.Parse("6f1c2a5e-0000-4000-8000-000000000001");
    private static readonly DateTime From = new(2026, 12, 18, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

    private static StructureEnvelope.Membership Cascade() =>
        new(Sid, "CASCADE", "SLAVE", "VALVE", From, new[] { new StructureEnvelope.Partner("TIC10403", "MASTER") });

    private static List<string> Problems(string kind, string json)
    {
        var problems = new List<string>();
        StructureSettings.Check(kind, JsonDocument.Parse(json).RootElement, problems);
        return problems;
    }

    // ---------------------------------------------------------------- CHG-415 loop class
    [Fact]
    public void T28_T29_a_declared_measurement_kind_and_operation_class_are_stored_and_published_only_when_not_the_default()
    {
        LoopClasses.ToJson(new LoopClassRequest("voted_2oo3", null)).Should().Be("""{"measurementKind":"VOTED_2OO3"}""");
        LoopClasses.ToJson(new LoopClassRequest("COMPENSATED", "batch_recipe"))
            .Should().Be("""{"measurementKind":"COMPENSATED","operationClass":"BATCH_RECIPE"}""");
        LoopClasses.ToJson(new LoopClassRequest("DIRECT", "CONTINUOUS")).Should().BeNull("the defaults are not a declaration");
        LoopClasses.ToJson(new LoopClassRequest(" ", null)).Should().BeNull();
        LoopClasses.ToJson(null).Should().BeNull();

        var json = StructureEnvelope.StructureJson(null, null, null, """{"measurementKind":"MEDIAN_SELECTED","operationClass":"BATCH_RECIPE"}""");
        json.Should().Be("""{"version":1,"normalMode":null,"measurementKind":"MEDIAN_SELECTED","operationClass":"BATCH_RECIPE","memberships":[]}""");
    }

    [Fact]
    public void A_loop_without_a_declaration_keeps_its_envelope_byte_identical()
    {
        var before = StructureEnvelope.StructureJson("cas", new[] { Cascade() });
        StructureEnvelope.StructureJson("cas", new[] { Cascade() }, null, null).Should().Be(before);
        StructureEnvelope.StructureJson("cas", new[] { Cascade() }, null, """{"measurementKind":"DIRECT"}""").Should().Be(before);
        StructureEnvelope.StructureJson("cas", new[] { Cascade() }, null, "not json").Should().Be(before);
        StructureEnvelope.StructureJson("cas", new[] { Cascade() }, null, """{"measurementKind":"SOMETHING"}""").Should().Be(before);
    }

    [Fact]
    public void An_unknown_word_is_refused_with_the_allowed_values()
    {
        var bad = () => LoopClasses.ToJson(new LoopClassRequest("TRIPLE", null));
        bad.Should().Throw<StructureValidationException>().WithMessage("*DIRECT, VOTED_2OO3, MEDIAN_SELECTED, COMPENSATED*");
        var badOp = () => LoopClasses.ToJson(new LoopClassRequest(null, "VFD"));
        badOp.Should().Throw<StructureValidationException>().WithMessage("*CONTINUOUS, BATCH_RECIPE*");
        LoopClasses.View("FIC1", null).Should().Be(new LoopClassView("FIC1", "DIRECT", "CONTINUOUS"));
        LoopClasses.View("FIC1", """{"measurementKind":"VOTED_2OO3"}""").MeasurementKind.Should().Be("VOTED_2OO3");
    }

    [Fact]
    public void The_contract_lists_the_loop_class_words()
    {
        var c = JsonDocument.Parse(RoleDefaults.RawJson).RootElement.GetProperty("loop_class");
        c.GetProperty("measurementKind").GetProperty("values").EnumerateArray().Select(v => v.GetString()).Should().Equal(LoopClasses.MeasurementKinds);
        c.GetProperty("operationClass").GetProperty("values").EnumerateArray().Select(v => v.GetString()).Should().Equal(LoopClasses.OperationClasses);
    }

    // ---------------------------------------------------------------- CHG-417 cascade settings
    [Fact]
    public void Cascade_link_settings_and_levels_are_validated()
    {
        Problems("CASCADE", """{"linkBias":-2.5,"linkRateLimit":0.2,"cascadeLevels":3}""").Should().BeEmpty();
        Problems("CASCADE", """{"linkBias":"x"}""").Should().Equal("The link bias must be a number.");
        Problems("CASCADE", """{"linkRateLimit":0}""").Should().Equal("The link rate limit must be a number above 0.");
        Problems("CASCADE", """{"cascadeLevels":2.5}""").Should().ContainSingle().Which.Should().Contain("whole number from 2 to 6");
        Problems("CASCADE", """{"cascadeLevels":7}""").Should().ContainSingle();
        Problems("CASCADE", """{"note":"anything else is kept"}""").Should().BeEmpty();
    }

    [Fact]
    public void T06_the_cascade_membership_carries_its_valid_link_settings_to_the_engine()
    {
        var attached = StructureEnvelope.AttachSettings(new Dictionary<string, List<StructureEnvelope.Membership>> { ["FIC1"] = new() { Cascade() } },
            new Dictionary<Guid, (string, string?)> { [Sid] = ("CASCADE", """{"cascadeLevels":2,"linkRateLimit":0.5,"linkBias":1,"linkBiasNote":"x"}""") });
        StructureEnvelope.StructureJson("cas", attached["FIC1"]).Should().EndWith(
            "\"partners\":[{\"loopId\":\"TIC10403\",\"role\":\"MASTER\"}],\"settings\":{\"linkBias\":1,\"linkRateLimit\":0.5,\"cascadeLevels\":2}}]}");
        StructureSettings.ForEnvelope("CASCADE", """{"linkRateLimit":-1}""").Should().BeNull("an invalid stored value is never sent");
    }

    [Fact]
    public void A_recalculation_gets_the_cascade_settings_and_the_loop_class_as_the_live_envelope_does()
    {
        var b = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var bms = new DateTimeOffset(b).ToUnixTimeMilliseconds();
        var members = new[] { new TimelineMember(Sid, "FIC-1", "SLAVE", "VALVE"), new TimelineMember(Sid, "TIC-1", "MASTER", "SLAVE_SP") };
        var modes = new Dictionary<string, string?> { ["FIC-1"] = "CAS", ["TIC-1"] = null };
        var structure = new TimelineStructure(Sid, "CASCADE", "CONFIRMED", b, null, b, null, """{"linkBias":1.5,"cascadeLevels":3}""");
        var segs = StructureTimeline.Build(new[] { "FIC-1" }, bms, bms + 3_600_000L, new[] { structure }, members, modes,
            Array.Empty<TimelinePairRecord>(), new Dictionary<string, string?> { ["fic-1"] = """{"measurementKind":"VOTED_2OO3"}""" });
        var slave = segs.Single(x => x.LoopId == "FIC-1").Structure;
        slave.Should().Contain("\"measurementKind\":\"VOTED_2OO3\"").And.EndWith("\"settings\":{\"linkBias\":1.5,\"cascadeLevels\":3}}]}");
        segs.Single(x => x.LoopId == "TIC-1").Structure.Should().NotContain("measurementKind").And.Contain("\"cascadeLevels\":3");
        // without parameters and classes: exactly as before
        StructureTimeline.Build(new[] { "FIC-1" }, bms, bms + 3_600_000L, new[] { structure with { Parameters = null } }, members, modes,
            Array.Empty<TimelinePairRecord>()).Single(x => x.LoopId == "FIC-1").Structure.Should().NotContain("settings");
    }

    // ---------------------------------------------------------------- CHG-419 health mask in the KPIs
    private static KpiLoopRow Row(string diagnosis) => new()
    {
        LoopId = "FIC1", Diagnosis = diagnosis, WindowEnd = Now.AddMinutes(-10), AutoPct = 0.2, ManualPct = 0.8, SaturationPct = 0.5,
        NormalModeDetail = new KpiNormalModeDetail { RequiredDuty = "ALWAYS" },
        Cascade = new KpiCascade { StructureId = Sid.ToString(), Role = "SLAVE", ClosedShare = 0.2, UnknownShare = 0.0 },
    };

    [Fact]
    public void A_health_masked_window_feeds_no_time_share_KPI()
    {
        var t = new KpiThresholds();
        var masked = FleetKpiClassifier.Classify(Row("EXCLUDED_INSTRUMENT_HEALTH"), t, Now);
        (masked.NormalModeMeasured, masked.ManualModeMeasured, masked.SaturationMeasured, masked.CascadeMeasured)
            .Should().Be((false, false, false, false));
        (masked.State, masked.Reason).Should().Be((KpiState.NotAssessable, "INSTRUMENT_HEALTH"));

        var manual = FleetKpiClassifier.Classify(Row("EXCLUDED_MODE"), t, Now);
        (manual.ManualModeMeasured, manual.SaturationMeasured, manual.CascadeMeasured).Should().Be((true, true, true), "an unmasked window still counts");
    }

    [Fact]
    public void A_not_supported_loop_is_not_assessable_with_its_own_reason()
    {
        var l = FleetKpiClassifier.Classify(Row("EXCLUDED_NOT_SUPPORTED"), new KpiThresholds(), Now);
        (l.State, l.Reason).Should().Be((KpiState.NotAssessable, "NOT_SUPPORTED"));
        // an unsupported window is unobservable for the episodes: it opens nothing and closes nothing
        Traverse.CplmApi.Services.EventFrameLifecycle.Classify("EXCLUDED_NOT_SUPPORTED").Should().Be(Traverse.CplmApi.Services.ResultClass.Unobservable);
    }
}
