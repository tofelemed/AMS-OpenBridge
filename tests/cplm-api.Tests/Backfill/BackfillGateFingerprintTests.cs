// CHG-233 final review, the recalculated gate result rule without a database:
//   B-I2  a replacement whose fingerprint (diagnosis + gate statuses + sample_count + bundle_hash) equals the stored row's is
//         Unchanged: nothing written, no revision, counted - a second run over the same range changes nothing;
//   C-I3  a row with top-level "historian_quality_assumed": true may only insert a missing window, never replace (counted);
//   (a)   a BACKFILL row without analysis_run_id is dropped and counted before any database work.
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Traverse.CplmApi.Data;
using Traverse.CplmApi.Services.Backfill;
using Xunit;

namespace Traverse.CplmApi.Tests.Backfill;

public sealed class BackfillGateFingerprintTests
{
    private static readonly DateTime End = new(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);
    private static readonly Guid ThisRun = Guid.Parse("11111111-2222-4333-8444-555555555555");
    private static readonly Guid EarlierRun = Guid.Parse("99999999-8888-4777-8666-555555555555");

    private static StoredLiveGate Stored(string diagnosis = "NO_CALL", int samples = 8640, string hash = "profile:job",
        string gates = """{"G0":"PASS","G5":"WARN"}""", Guid? run = null) =>
        new(42, End, diagnosis, samples, hash, run ?? EarlierRun) { Gates = BackfillGateRule.CanonicalGates(gates) };

    private static JsonElement Message(string diagnosis = "NO_CALL", int samples = 8640, string? hash = "profile:job",
        string gates = """{"G5":"WARN","G0":"PASS"}""", bool? assumed = null)
    {
        var o = new Dictionary<string, object?>
        {
            ["loop_id"] = "FIC-101", ["window_kind"] = "12h", ["windowEndMs"] = 1_763_640_000_000L, ["purpose"] = "BACKFILL",
            ["diagnosis"] = diagnosis, ["sample_count"] = samples, ["analysis_run_id"] = ThisRun.ToString(),
            ["mae"] = 0.25, ["method_run_ids"] = new { G0 = Guid.NewGuid() }, ["gates"] = JsonDocument.Parse(gates).RootElement,
        };
        if (hash is not null) o["bundle_hash"] = hash;
        if (assumed is not null) o["historian_quality_assumed"] = assumed;
        return JsonDocument.Parse(JsonSerializer.Serialize(o)).RootElement;
    }

    private static BackfillGateAction Decide(StoredLiveGate? stored, JsonElement m, string mode = BackfillGateRule.RecalculateAll,
        bool assumedMayReplace = false) =>
        BackfillGateRule.Decide(stored, m.GetProperty("sample_count").GetInt32(), mode, ThisRun, false,
            BackfillGateRule.FingerprintOf(m), BackfillGateRule.QualityAssumed(m), assumedMayReplace);

    [Fact]
    public void Same_result_again_is_unchanged_in_recalculate_all()
        => Decide(Stored(), Message()).Should().Be(BackfillGateAction.Unchanged,
            "same diagnosis, gate statuses (in any key order), samples and hash: nothing to replace, no revision");

    [Fact]
    public void Same_incomplete_result_again_is_unchanged_in_fill_gaps()
        => Decide(Stored("INSUFFICIENT_DATA", 4000), Message("INSUFFICIENT_DATA", 4000), BackfillGateRule.FillGaps)
            .Should().Be(BackfillGateAction.Unchanged, "a second fill-gaps run over a window that is still incomplete writes nothing");

    [Fact]
    public void Any_fingerprint_part_that_differs_is_replaced()
    {
        Decide(Stored(), Message(diagnosis: "SUSPECTED_OSCILLATION")).Should().Be(BackfillGateAction.Replace, "diagnosis");
        Decide(Stored(), Message(gates: """{"G0":"PASS","G5":"FAIL"}""")).Should().Be(BackfillGateAction.Replace, "a gate status");
        Decide(Stored(), Message(gates: """{"G0":"PASS","G5":"WARN","G9":"PASS"}""")).Should().Be(BackfillGateAction.Replace, "one more gate");
        Decide(Stored(), Message(samples: 8700)).Should().Be(BackfillGateAction.Replace, "more samples");
        Decide(Stored(), Message(hash: "profile:other")).Should().Be(BackfillGateAction.Replace, "another bundle");
        Decide(Stored(hash: "legacy"), Message(hash: null)).Should().Be(BackfillGateAction.Unchanged,
            "a message without a hash is bound as legacy, as the live binder does");
    }

    [Fact]
    public void Other_rules_still_come_first()
    {
        Decide(null, Message()).Should().Be(BackfillGateAction.Insert);
        Decide(Stored(run: ThisRun), Message()).Should().Be(BackfillGateAction.Skip, "a redelivery of this run's own row");
        Decide(Stored(samples: 9000), Message(samples: 8640)).Should().Be(BackfillGateAction.Skip, "fewer samples never replace");
        Decide(Stored(), Message(), BackfillGateRule.FillGaps).Should().Be(BackfillGateAction.Skip, "fill-gaps keeps a complete row");
        BackfillGateRule.Decide(Stored(), 8640, BackfillGateRule.RecalculateAll, ThisRun).Should().Be(BackfillGateAction.Replace,
            "no fingerprint given: the earlier behaviour");
        BackfillGateRule.Stored(BackfillGateAction.Unchanged).Should().BeFalse("no KPI history point for an unchanged row");
    }

    [Theory]
    [InlineData(BackfillGateRule.FillGaps, "INSUFFICIENT_DATA")]
    [InlineData(BackfillGateRule.RecalculateAll, "INSUFFICIENT_DATA")]
    [InlineData(BackfillGateRule.RecalculateAll, "NO_CALL")]
    public void Row_on_assumed_quality_never_replaces_with_the_switch_off(string mode, string storedDiagnosis)
        => Decide(Stored(storedDiagnosis, 4000), Message("NO_CALL", 8640, assumed: true), mode)
            .Should().Be(BackfillGateAction.KeptAssumedQuality, "ruling (b): it may only insert a missing row");

    // CHG-242 (owner decision Q2): with Cplm:Backfill:AssumedQualityMayReplace on, more samples replace; the same count is kept
    // (the fingerprint holds the sample count, so a replacement with more samples is never Unchanged)
    [Theory]
    [InlineData(BackfillGateRule.FillGaps, "INSUFFICIENT_DATA")]
    [InlineData(BackfillGateRule.RecalculateAll, "INSUFFICIENT_DATA")]
    [InlineData(BackfillGateRule.RecalculateAll, "NO_CALL")]
    public void Row_on_assumed_quality_replaces_only_with_more_samples_with_the_switch_on(string mode, string storedDiagnosis)
    {
        Decide(Stored(storedDiagnosis, 4000), Message("NO_CALL", 8640, assumed: true), mode, assumedMayReplace: true)
            .Should().Be(BackfillGateAction.Replace);
        Decide(Stored(storedDiagnosis, 8640), Message("SUSPECTED_OSCILLATION", 8640, assumed: true), mode, assumedMayReplace: true)
            .Should().Be(BackfillGateAction.KeptAssumedQuality, "the same sample count: C-I3's own case");
    }

    [Fact]
    public void Row_on_assumed_quality_fills_a_missing_window()
    {
        Decide(null, Message(assumed: true)).Should().Be(BackfillGateAction.Insert);
        Decide(Stored(run: ThisRun), Message(assumed: true)).Should().Be(BackfillGateAction.Skip, "its own insert, redelivered");
        BackfillGateRule.QualityAssumed(Message(assumed: false)).Should().BeFalse();
        BackfillGateRule.QualityAssumed(Message()).Should().BeFalse("only a top-level true counts");
    }

    [Fact]
    public void Gate_statuses_are_compared_whatever_their_order()
    {
        BackfillGateRule.CanonicalGates("""{"G5":"WARN","G0":"PASS","G10":null}""").Should().Be("G0=PASS;G10=null;G5=WARN");
        BackfillGateRule.CanonicalGates(null).Should().Be("");
        BackfillGateRule.CanonicalGates("not json").Should().Be("");
        BackfillGateRule.CanonicalGates("[1]").Should().Be("");
        BackfillGateSql.FindLive.Should().Contain("(payload->'gates')::text AS gates", "the stored row's statuses are read under the lock");
    }

    [Fact]
    public async Task Row_without_a_run_id_is_dropped_and_counted_without_a_database()
    {
        var stats = new BackfillGateStats();
        var writer = new BackfillGateWriter(NullLogger.Instance, stats);
        const string json = """{"loop_id":"FIC-101","window_kind":"12h","windowEndMs":1763640000000,"purpose":"BACKFILL","sample_count":8640}""";
        var opened = false;
        Func<CancellationToken, ValueTask<NpgsqlConnection>> open = _ => { opened = true; throw new InvalidOperationException("no database here"); };

        var action = await writer.PersistAsync(open, JsonDocument.Parse(json).RootElement, "FIC-101", json, CancellationToken.None);

        action.Should().Be(BackfillGateAction.DroppedNoRun);
        opened.Should().BeFalse("never stored as an unmarked live row");
        (stats.DroppedNoRun, stats.Failed, stats.Inserted, stats.Replaced, stats.Skipped).Should().Be((1L, 0L, 0L, 0L, 0L));
    }

    [Fact]
    public void Stats_count_unchanged_and_assumed_quality_rows()
    {
        var stats = new BackfillGateStats();
        stats.On(BackfillGateAction.Unchanged, ThisRun);
        stats.On(BackfillGateAction.Unchanged, ThisRun);
        stats.On(BackfillGateAction.KeptAssumedQuality, ThisRun);

        (stats.Unchanged, stats.KeptAssumedQuality, stats.Replaced, stats.Skipped).Should().Be((2L, 1L, 0L, 0L));
        stats.LastRunId.Should().Be(ThisRun);
    }
}
