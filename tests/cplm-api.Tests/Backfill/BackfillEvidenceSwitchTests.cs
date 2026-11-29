// CHG-239 (Task 6.2f): the evidence switch (Cplm:Backfill:EvidenceEnabled) and the validation of the three speed settings.
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Backfill;
using Xunit;
using static Traverse.CplmApi.Tests.Backfill.BackfillRecalcPlannerTests;

namespace Traverse.CplmApi.Tests.Backfill;

public sealed class BackfillEvidenceSwitchTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-28T14:05:10Z");
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static BackfillRecalcPlan PlanWith(bool? evidenceEnabled) =>
        BackfillRecalcPlanner.Plan(Info("2026-11-27T07:00Z", "2026-11-27T12:00Z", "2026-11-27T16:05Z"),
            new[] { Loop("FIC-101") }, 3, BackfillBundleHistory.None, Array.Empty<StoredGateWindow>(),
            evidenceEnabled: evidenceEnabled ?? true);

    private static string[] ArgTokens(BackfillRecalcPlan plan) =>
        CplmRecomputeService.BackfillArgs(plan.Segments.Single(), Guid.NewGuid(), "kafka:9092", null, 2, BackfillRecalcModeTests.Clock,
            evidenceEnabled: plan.EvidenceEnabled).Split(' ');

    private static JsonElement Manifest(BackfillRecalcPlan plan) =>
        JsonDocument.Parse(JsonSerializer.Serialize(CplmRecomputeService.BackfillManifest(plan, plan.Segments.Single()))).RootElement;

    [Fact]
    public void Evidence_off_sends_evidence_emit_none_and_keeps_the_plant_clock()
    {
        var t = ArgTokens(PlanWith(false));

        t[(Array.IndexOf(t, "--evidence-emit") + 1)..][0].Should().Be("none");
        t.Should().Contain("--plant-time-zone").And.Contain("--plant-day-start").And.Contain("--evidence-boundary-kinds");
        Manifest(PlanWith(false)).GetProperty("evidence_enabled").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public void Evidence_on_is_the_default_and_sends_no_evidence_emit()
    {
        var plan = PlanWith(null);

        plan.EvidenceEnabled.Should().BeTrue();
        ArgTokens(plan).Should().NotContain("--evidence-emit");
        Manifest(plan).GetProperty("evidence_enabled").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public void The_recorded_value_reads_back_and_an_old_manifest_without_it_reads_as_null()
    {
        var plan = PlanWith(false);
        var json = JsonSerializer.Serialize(CplmRecomputeService.BackfillManifest(plan, plan.Segments.Single()));
        BackfillRecalcStore.ParseRun(Guid.NewGuid(), "SUBMITTED", "job", DateTime.UtcNow, null, json)!.EvidenceEnabled.Should().BeFalse();

        var old = JsonSerializer.Serialize(JsonDocument.Parse(json).RootElement.EnumerateObject()
            .Where(p => p.Name != "evidence_enabled").ToDictionary(p => p.Name, p => p.Value));
        BackfillRecalcStore.ParseRun(Guid.NewGuid(), "SUBMITTED", "job", DateTime.UtcNow, null, old)!.EvidenceEnabled.Should().BeNull();
    }

    [Fact]
    public async Task Setting_changed_mid_backfill_replans_with_the_recorded_evidence_state()
    {
        var rig = BackfillRecalcRig.Create(settings: new BackfillRecalcOptions { MaxLoopsPerJob = 10, EvidenceEnabled = false });
        var ids = Enumerable.Range(1, 25).Select(i => $"LOOP-{i:D3}").ToArray();
        foreach (var id in ids) rig.Store.Loops.Add(Loop(id));
        await rig.Consumer.HandleAsync(new BackfillRunEvent(BackfillGuid, "LOADED", ids, Ms("2026-11-27T10:00Z"), Ms("2026-11-28T10:00Z"),
            "FILL_GAPS", 4321, "ingestion", DateTimeOffset.Parse("2026-11-28T14:05Z")).ToJson(), Now, Ct);
        rig.Store.Runs.Single().EvidenceEnabled.Should().BeFalse();
        rig.Flink.JobStates["job-0"] = "FINISHED";

        rig.Settings.EvidenceEnabled = true;               // changed while the backfill is open
        await rig.Restarted().Monitor.TickAsync(Now.AddSeconds(30), Ct);

        rig.Flink.Plans.Should().HaveCountGreaterThan(1).And.OnlyContain(p => !p.EvidenceEnabled, "the later parts keep what the first one used");
    }

    [Fact]
    public void Starter_plans_a_new_backfill_with_the_current_setting_and_a_replan_with_the_recorded_one()
    {
        var rig = BackfillRecalcRig.Create(settings: new BackfillRecalcOptions { EvidenceEnabled = false });
        rig.Store.Loops.Add(Loop("FIC-101"));
        var info = Info("2026-11-27T07:00Z", "2026-11-27T12:00Z", "2026-11-27T16:05Z", loops: "FIC-101");
        var starter = rig.Starter;

        starter.PlanAsync(info, Ct).Result.EvidenceEnabled.Should().BeFalse();
        starter.PlanAsync(info, Ct, 0, true).Result.EvidenceEnabled.Should().BeTrue();
    }

    [Fact]
    public async Task Health_shows_the_evidence_setting()
    {
        var off = new BackfillRecalcHealth(new FakeBackfillStore(), options: Options.Create(new BackfillRecalcOptions { EvidenceEnabled = false }));
        var json = JsonSerializer.Serialize(await off.SnapshotAsync(false, Ct), new JsonSerializerOptions(JsonSerializerDefaults.Web));

        JsonDocument.Parse(json).RootElement.GetProperty("settings").GetProperty("evidenceEnabled").GetBoolean().Should().BeFalse();
    }

    [Theory]
    [InlineData(1, 1, 0, true)]
    [InlineData(8, 168, 500, true)]
    [InlineData(2, 48, 20, true)]
    [InlineData(0, 48, 20, false)]
    [InlineData(9, 48, 20, false)]
    [InlineData(2, 0, 20, false)]
    [InlineData(2, 169, 20, false)]
    [InlineData(2, 48, -1, false)]
    [InlineData(2, 48, 501, false)]
    public void Speed_settings_are_checked_at_start_and_the_message_names_the_setting(int parallelism, int hours, int loops, bool valid)
    {
        var a = new BackfillSettingsValidator().Validate(null, new CplmRecomputeOptions { BackfillParallelism = parallelism });
        var b = new BackfillSettingsValidator().Validate(null, new BackfillRecalcOptions { MaxMarkHoursPerJob = hours, MaxLoopsPerJob = loops });

        (a.Succeeded && b.Succeeded).Should().Be(valid);
        if (parallelism is < 1 or > 8) a.FailureMessage.Should().Contain("CplmRecompute:BackfillParallelism");
        if (hours is < 1 or > 168) b.FailureMessage.Should().Contain("Cplm:Backfill:MaxMarkHoursPerJob");
        if (loops is < 0 or > 500) b.FailureMessage.Should().Contain("Cplm:Backfill:MaxLoopsPerJob");
    }
}
