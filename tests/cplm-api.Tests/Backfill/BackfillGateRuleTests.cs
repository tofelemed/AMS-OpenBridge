// CHG-233 (data-gap backfill, Task 3.3): the replace / insert / skip decision for a recalculated (purpose BACKFILL)
// gate result, without a database. The stored row is the LIVE / flink row of the same (loop, kind, window end),
// whatever its bundle hash; the run mode comes from analysis_run.manifest->>'mode' (missing = FILL_GAPS).
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Npgsql;
using Traverse.CplmApi.BackgroundServices;
using Traverse.CplmApi.Data;
using Traverse.CplmApi.Services.Backfill;
using Xunit;

namespace Traverse.CplmApi.Tests.Backfill;

public sealed class BackfillGateRuleTests
{
    private static readonly DateTime End = new(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);

    private static readonly Guid ThisRun = Guid.Parse("11111111-2222-4333-8444-555555555555");
    private static readonly Guid OtherRun = Guid.Parse("99999999-8888-4777-8666-555555555555");

    private static StoredLiveGate Stored(string? diagnosis, int samples, Guid? runId = null) =>
        new(Id: 42, WindowEnd: End, Diagnosis: diagnosis, SampleCount: samples, BundleHash: "profile:live", AnalysisRunId: runId);

    [Theory]
    [InlineData(BackfillGateRule.FillGaps)]
    [InlineData(BackfillGateRule.RecalculateAll)]
    public void Missing_live_row_is_inserted(string mode)
        => BackfillGateRule.Decide(null, 8640, mode).Should().Be(BackfillGateAction.Insert);

    [Theory]
    [InlineData(4000, 8640)]
    [InlineData(8640, 8640)]
    public void Incomplete_row_with_at_least_the_stored_samples_is_replaced(int stored, int incoming)
        => BackfillGateRule.Decide(Stored("INSUFFICIENT_DATA", stored), incoming, BackfillGateRule.FillGaps)
            .Should().Be(BackfillGateAction.Replace);

    [Theory]
    [InlineData("NO_CALL")]
    [InlineData("SUSPECTED_OSCILLATION")]
    [InlineData(null)]
    public void Complete_row_is_left_alone_in_fill_gaps_mode(string? diagnosis)
        => BackfillGateRule.Decide(Stored(diagnosis, 100), 8640, BackfillGateRule.FillGaps)
            .Should().Be(BackfillGateAction.Skip);

    [Fact]
    public void Recalculate_all_replaces_a_complete_row()
        => BackfillGateRule.Decide(Stored("NO_CALL", 8640), 8640, BackfillGateRule.RecalculateAll)
            .Should().Be(BackfillGateAction.Replace);

    [Theory]
    [InlineData("INSUFFICIENT_DATA", BackfillGateRule.FillGaps)]
    [InlineData("INSUFFICIENT_DATA", BackfillGateRule.RecalculateAll)]
    [InlineData("NO_CALL", BackfillGateRule.RecalculateAll)]
    public void Lower_sample_count_never_replaces(string diagnosis, string mode)
        => BackfillGateRule.Decide(Stored(diagnosis, 5000), 4999, mode).Should().Be(BackfillGateAction.Skip);

    [Theory]
    [InlineData("INSUFFICIENT_DATA", BackfillGateRule.FillGaps)]
    [InlineData("INSUFFICIENT_DATA", BackfillGateRule.RecalculateAll)]
    [InlineData("NO_CALL", BackfillGateRule.RecalculateAll)]
    public void Row_already_written_by_this_run_is_skipped(string diagnosis, string mode)
        // a redelivered message (at-least-once consumer, Flink restart): no second revision of the run's own result
        => BackfillGateRule.Decide(Stored(diagnosis, 8640, ThisRun), 8640, mode, ThisRun).Should().Be(BackfillGateAction.Skip);

    [Fact]
    public void Row_of_another_run_or_of_live_is_still_replaceable()
    {
        BackfillGateRule.Decide(Stored("INSUFFICIENT_DATA", 4000, OtherRun), 8640, BackfillGateRule.FillGaps, ThisRun)
            .Should().Be(BackfillGateAction.Replace);
        BackfillGateRule.Decide(Stored("INSUFFICIENT_DATA", 4000), 8640, BackfillGateRule.FillGaps, ThisRun)
            .Should().Be(BackfillGateAction.Replace);
        BackfillGateRule.Decide(Stored("INSUFFICIENT_DATA", 4000), 8640, BackfillGateRule.FillGaps, runId: null)
            .Should().Be(BackfillGateAction.Replace, "a message without a run id never matches a stored row");
    }

    [Fact]
    public void Replace_is_skipped_when_another_row_already_holds_the_job_hash()
    {
        BackfillGateRule.Decide(Stored("INSUFFICIENT_DATA", 4000), 8640, BackfillGateRule.FillGaps, ThisRun, jobHashHeldByAnotherRow: true)
            .Should().Be(BackfillGateAction.Skip, "taking the job's hash would collide with the other row's unique key");
        BackfillGateRule.Decide(null, 8640, BackfillGateRule.FillGaps, ThisRun, jobHashHeldByAnotherRow: true)
            .Should().Be(BackfillGateAction.Insert, "only a replacement takes over a hash");
    }

    // CHG-242 (owner decision Q2, 1 Dec): a result resting on historian samples stored without a quality may replace a
    // stored result only when it holds MORE samples (the gap it fills, Cplm:Backfill:AssumedQualityMayReplace on); equal or
    // fewer keeps the stored row (counted as kept); off = ruling (b) as before; real quality is untouched by the switch.
    [Theory]
    [InlineData("NO_CALL", BackfillGateRule.RecalculateAll)]
    [InlineData("INSUFFICIENT_DATA", BackfillGateRule.RecalculateAll)]
    [InlineData("INSUFFICIENT_DATA", BackfillGateRule.FillGaps)]
    public void Assumed_quality_row_with_more_samples_replaces_with_the_switch_on(string diagnosis, string mode)
        => BackfillGateRule.Decide(Stored(diagnosis, 680), 720, mode, ThisRun, qualityAssumed: true, assumedMayReplace: true)
            .Should().Be(BackfillGateAction.Replace);

    [Theory]
    [InlineData(680)]
    [InlineData(679)]
    public void Assumed_quality_row_without_more_samples_is_kept(int incoming)
        => BackfillGateRule.Decide(Stored("NO_CALL", 680), incoming, BackfillGateRule.RecalculateAll, ThisRun,
                qualityAssumed: true, assumedMayReplace: true)
            .Should().Be(BackfillGateAction.KeptAssumedQuality, "the same or fewer samples: C-I3's own case, the stored row stays");

    [Fact]
    public void Assumed_quality_row_is_kept_whatever_its_samples_with_the_switch_off()
    {
        BackfillGateRule.Decide(Stored("NO_CALL", 680), 720, BackfillGateRule.RecalculateAll, ThisRun, qualityAssumed: true, assumedMayReplace: false)
            .Should().Be(BackfillGateAction.KeptAssumedQuality, "off restores ruling (b)");
        BackfillGateRule.Decide(Stored("INSUFFICIENT_DATA", 680), 720, BackfillGateRule.FillGaps, ThisRun, qualityAssumed: true)
            .Should().Be(BackfillGateAction.KeptAssumedQuality, "the rule alone (no switch passed) is ruling (b); the setting turns it on");
    }

    [Fact]
    public void Assumed_quality_row_with_more_samples_still_meets_the_other_rules()
    {
        BackfillGateRule.Decide(Stored("NO_CALL", 680), 720, BackfillGateRule.FillGaps, ThisRun, qualityAssumed: true, assumedMayReplace: true)
            .Should().Be(BackfillGateAction.Skip, "fill-gaps keeps a complete row, whatever the quality");
        BackfillGateRule.Decide(Stored("NO_CALL", 680, ThisRun), 720, BackfillGateRule.RecalculateAll, ThisRun, qualityAssumed: true, assumedMayReplace: true)
            .Should().Be(BackfillGateAction.Skip, "its own row, redelivered");
        BackfillGateRule.Decide(Stored("INSUFFICIENT_DATA", 680), 720, BackfillGateRule.FillGaps, ThisRun, jobHashHeldByAnotherRow: true,
                qualityAssumed: true, assumedMayReplace: true)
            .Should().Be(BackfillGateAction.Skip, "the job's hash is held by another row");
        BackfillGateRule.Decide(null, 720, BackfillGateRule.FillGaps, ThisRun, qualityAssumed: true, assumedMayReplace: false)
            .Should().Be(BackfillGateAction.Insert, "a missing window is filled either way");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Row_on_real_quality_is_unaffected_by_the_switch(bool on)
    {
        BackfillGateRule.Decide(Stored("NO_CALL", 680), 680, BackfillGateRule.RecalculateAll, ThisRun, assumedMayReplace: on)
            .Should().Be(BackfillGateAction.Replace);
        BackfillGateRule.Decide(Stored("NO_CALL", 680), 679, BackfillGateRule.RecalculateAll, ThisRun, assumedMayReplace: on)
            .Should().Be(BackfillGateAction.Skip);
        BackfillGateRule.Decide(Stored("NO_CALL", 680), 720, BackfillGateRule.FillGaps, ThisRun, assumedMayReplace: on)
            .Should().Be(BackfillGateAction.Skip);
        BackfillGateRule.Decide(Stored("INSUFFICIENT_DATA", 680), 680, BackfillGateRule.FillGaps, ThisRun, assumedMayReplace: on)
            .Should().Be(BackfillGateAction.Replace);
    }

    [Theory]
    [InlineData(0L, true, null)]
    [InlineData(12L, true, "12 results unchanged: no new samples in their time range")]
    [InlineData(1L, true, "1 result unchanged: no new samples in its time range")]
    [InlineData(12L, false, "12 results unchanged")]
    [InlineData(1L, false, "1 result unchanged")]
    public void Kept_note_is_one_plain_sentence(long kept, bool assumedMayReplace, string? expected)
        => BackfillGateRule.KeptNote(kept, assumedMayReplace).Should().Be(expected);

    [Theory]
    [InlineData(null, BackfillGateRule.FillGaps)]
    [InlineData("", BackfillGateRule.FillGaps)]
    [InlineData("FILL_GAPS", BackfillGateRule.FillGaps)]
    [InlineData("something else", BackfillGateRule.FillGaps)]
    [InlineData("RECALCULATE_ALL", BackfillGateRule.RecalculateAll)]
    [InlineData(" recalculate_all ", BackfillGateRule.RecalculateAll)]
    public void Mode_is_fill_gaps_unless_the_run_says_recalculate_all(string? manifestMode, string expected)
        => BackfillGateRule.NormalizeMode(manifestMode).Should().Be(expected);

    [Theory]
    [InlineData("BACKFILL", true)]
    [InlineData(" backfill ", true)]
    [InlineData("LIVE", false)]
    [InlineData("EVALUATE", false)]
    [InlineData(null, false)]
    [InlineData("", false)]
    public void Only_purpose_backfill_takes_the_backfill_path(string? purpose, bool expected)
        => BackfillGateRule.IsBackfill(purpose).Should().Be(expected);

    [Fact]
    public void Stamp_adds_recalculated_at_and_keeps_every_other_field()
    {
        const string json = """{"loop_id":"FIC-101","purpose":"BACKFILL","sample_count":8640,"mae":0.125,"gates":{"G0":"PASS"},"bundle_hash":"profile:job"}""";
        var at = new DateTimeOffset(2026, 11, 28, 10, 15, 0, TimeSpan.Zero);

        var stamped = JsonDocument.Parse(BackfillGateRule.StampPayload(json, at)).RootElement;

        stamped.GetProperty("recalculated_at").GetString().Should().Be("2026-11-28T10:15:00.000Z");
        stamped.GetProperty("loop_id").GetString().Should().Be("FIC-101");
        stamped.GetProperty("purpose").GetString().Should().Be("BACKFILL", "the payload stays the message as received");
        stamped.GetProperty("sample_count").GetInt32().Should().Be(8640);
        stamped.GetProperty("mae").GetDouble().Should().Be(0.125);
        stamped.GetProperty("gates").GetProperty("G0").GetString().Should().Be("PASS");
        stamped.GetProperty("bundle_hash").GetString().Should().Be("profile:job");
    }

    [Fact]
    public void Stamp_overwrites_an_earlier_recalculated_at_and_leaves_a_non_object_alone()
    {
        var at = new DateTimeOffset(2026, 11, 28, 15, 30, 0, TimeSpan.FromHours(5));   // stored as UTC
        var stamped = JsonDocument.Parse(BackfillGateRule.StampPayload("""{"recalculated_at":"2026-01-01T00:00:00Z"}""", at)).RootElement;
        stamped.GetProperty("recalculated_at").GetString().Should().Be("2026-11-28T10:30:00.000Z");

        BackfillGateRule.StampPayload("[1,2]", at).Should().Be("[1,2]");
    }
}

/// <summary>The statements' shape, without a database: every placeholder is bound, and a replacement keeps the key.</summary>
public sealed class BackfillGateSqlShapeTests
{
    private static readonly string[] KeptByReplacement = { "loopId", "windowKind", "source", "purpose" };

    private static HashSet<string> BoundByTheLiveConsumer()
    {
        const string json = """{"loop_id":"L","window_kind":"12h","windowStartMs":1763596800000,"windowEndMs":1763640000000,"purpose":"BACKFILL"}""";
        using var cmd = new NpgsqlCommand();
        CplmResultConsumerService.BindGateParameters(cmd, JsonDocument.Parse(json).RootElement, "L", json);
        return cmd.Parameters.Select(p => p.ParameterName).ToHashSet();
    }

    private static HashSet<string> Placeholders(string sql) =>
        Regex.Matches(sql, @"(?<![:@])@(\w+)").Select(m => m.Groups[1].Value).ToHashSet();

    [Fact]
    public void Insert_takes_the_live_column_list_and_never_updates()
    {
        BackfillGateSql.InsertLive.Should().StartWith(CplmResultConsumerService.GateUpsertSql[..40]);
        BackfillGateSql.InsertLive.Should().EndWith("ON CONFLICT (loop_id, window_kind, window_end, source, bundle_hash) DO NOTHING");
        BackfillGateSql.InsertLive.Should().NotContain("DO UPDATE");
        Placeholders(BackfillGateSql.InsertLive).Should().BeSubsetOf(BoundByTheLiveConsumer());
    }

    [Fact]
    public void Replacement_keeps_the_key_purpose_and_source_and_takes_the_job_hash_and_revision()
    {
        var used = Placeholders(BackfillGateSql.ReplaceInPlace);
        used.Should().BeSubsetOf(BoundByTheLiveConsumer().Except(KeptByReplacement).Append("id"));
        used.Should().Contain(new[] { "id", "winEnd", "samples", "payload", "analysisRunId", "bundleHash", "resultRevision" });
        var set = BackfillGateSql.ReplaceInPlace.Split("WHERE")[0];
        foreach (var column in new[] { "loop_id =", "window_kind =", "window_end =", "purpose =", "source =" })
            set.Should().NotContain(column);
        set.Should().Contain("bundle_hash = @bundleHash").And.Contain("result_revision = @resultRevision");
        set.Should().NotContain("GREATEST", "the revision is the job's, as the live upsert writes it (no bump)");
    }

    [Fact]
    public void Lookup_and_revision_copy_name_only_what_they_bind()
    {
        Placeholders(BackfillGateSql.FindLive).Should().BeEquivalentTo(new[] { "loopId", "windowKind", "winEnd" });
        Placeholders(BackfillGateSql.CopyToRevision).Should().BeEquivalentTo(new[] { "id", "winEnd", "analysisRunId" });
        Placeholders(BackfillGateSql.HashHeldByAnotherRow).Should().BeEquivalentTo(new[] { "loopId", "windowKind", "winEnd", "bundleHash", "id" });
        BackfillGateSql.HashHeldByAnotherRow.Should().Contain("source = 'flink'").And.Contain("id <> @id");
        BackfillGateSql.FindLive.Should().Contain("analysis_run_id");
        BackfillGateSql.FindLive.Should().Contain("purpose = 'LIVE' AND source = 'flink'").And.Contain("FOR UPDATE");
    }
}
