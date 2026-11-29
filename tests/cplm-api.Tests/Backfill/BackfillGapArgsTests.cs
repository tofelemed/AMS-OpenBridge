// CHG-239 (Task 6.2i): the run's loaded range goes to every job as --gap-from-ms / --gap-to-ms and is recorded on the part.
using System.Text.Json;
using FluentAssertions;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Backfill;
using Xunit;
using static Traverse.CplmApi.Tests.Backfill.BackfillRecalcPlannerTests;

namespace Traverse.CplmApi.Tests.Backfill;

public sealed class BackfillGapArgsTests
{
    private static readonly BackfillRunInfo Run = Info("2026-11-27T07:00Z", "2026-11-27T12:00Z", "2026-11-27T16:05Z");

    private static BackfillRecalcPlan Plan(bool sendGap = true) =>
        BackfillRecalcPlanner.Plan(Run, new[] { Loop("FIC-101") }, 3, BackfillBundleHistory.None, Array.Empty<StoredGateWindow>(), sendGap: sendGap);

    private static string[] Tokens(BackfillRecalcPlan p) =>
        CplmRecomputeService.BackfillArgs(p.Segments.Single(), Guid.NewGuid(), "kafka:9092", null, 2, BackfillRecalcModeTests.Clock,
            gapFromMs: p.GapFromMs, gapToMs: p.GapToMs).Split(' ');

    private static JsonElement Manifest(BackfillRecalcPlan p) =>
        JsonDocument.Parse(JsonSerializer.Serialize(CplmRecomputeService.BackfillManifest(p, p.Segments.Single()))).RootElement;

    [Fact]
    public void Args_carry_the_runs_from_and_to()
    {
        var t = Tokens(Plan());

        t[Array.IndexOf(t, "--gap-from-ms") + 1].Should().Be(Run.FromMs.ToString());
        t[Array.IndexOf(t, "--gap-to-ms") + 1].Should().Be(Run.ToMs.ToString());
    }

    [Fact]
    public void Manifest_records_the_gap_and_it_reads_back()
    {
        var plan = Plan();
        var m = Manifest(plan);

        m.GetProperty("gap_from_ms").GetInt64().Should().Be(Run.FromMs);
        m.GetProperty("gap_to_ms").GetInt64().Should().Be(Run.ToMs);
        var row = BackfillRecalcStore.ParseRun(Guid.NewGuid(), "SUBMITTED", "job", DateTime.UtcNow, null, m.GetRawText())!;
        (row.GapFromMs, row.GapToMs).Should().Be((Run.FromMs, Run.ToMs));
    }

    [Fact]
    public void Legacy_replan_without_a_recorded_gap_sends_none()
    {
        var legacy = Plan(sendGap: false);
        var t = Tokens(legacy);

        t.Should().NotContain("--gap-from-ms").And.NotContain("--gap-to-ms");
        var json = JsonSerializer.Serialize(JsonDocument.Parse(Manifest(legacy).GetRawText()).RootElement.EnumerateObject()
            .Where(p => !p.Name.StartsWith("gap_")).ToDictionary(p => p.Name, p => p.Value));
        var row = BackfillRecalcStore.ParseRun(Guid.NewGuid(), "SUBMITTED", "job", DateTime.UtcNow, null, json)!;
        row.GapFromMs.Should().BeNull();
        Tokens(Plan(sendGap: row.GapFromMs is not null)).Should().NotContain("--gap-from-ms");
    }
}
