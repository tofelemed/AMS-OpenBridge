// CHG-235 (data-gap backfill, Task 4.3 Part B, fix round 1 - controller ruling): the backfill topic gives no order against
// the live topic, so the live INSERT is guarded too, not only the conflict. A live condition (insert or update) is skipped
// and counted ("live condition superseded by recalculation") when a recalculated condition (evidence carries an
// analysis_run_id) of the same loop, gate and kind meets its span; every other live condition is written as before. One
// statement, one lookup on a partial index that holds only recalculated rows. A recalculated condition blocked by a
// still-open live row is logged at Warning, with both spans, and counted. No database here.
using System.Globalization;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Backfill;
using Xunit;

namespace Traverse.CplmApi.Tests.Backfill;

public sealed class BackfillConditionLiveGuardTests
{
    private static readonly Guid Run = Guid.Parse("11111111-2222-4333-8444-555555555555");
    private const string Loop = "ZZ_BACKFILL_CONDITION_LOOP";
    private const long Min = 60_000;
    private const long T0 = 1_789_600_000_000;
    private const long GapTo = T0 + 70 * Min;
    private const long TEnd = T0 + 180 * Min;

    [Theory]
    [InlineData(T0, TEnd, true)]                          // the same start: the same condition
    [InlineData(GapTo, TEnd, true)]                       // the live restart after the gap, redelivered after the run's record
    [InlineData(GapTo, GapTo + Min, true)]                // its OPEN record
    [InlineData(T0 - 30 * Min, T0 + Min, true)]           // a late live record of the part before the gap
    [InlineData(TEnd, TEnd + 10 * Min, false)]            // starts where the recalculated one ended: touching, not overlapping
    [InlineData(T0 - 30 * Min, T0, false)]                // ends where it started: touching
    [InlineData(TEnd + 60 * Min, TEnd + 90 * Min, false)] // outside any recalculated span: written as before
    public void Live_condition_is_superseded_only_when_its_span_meets_a_recalculated_one(long liveStart, long liveEnd, bool superseded)
        => BackfillConditionRule.SpansMeet(T0, TEnd, liveStart, liveEnd).Should().Be(superseded);

    [Fact]
    public void Live_write_is_one_statement_that_skips_a_condition_a_recalculation_covers()
    {
        var sql = ConditionEventStore.LiveUpsertSql;
        // the guard is on the insert itself, so a deleted live restart that comes back is not inserted again
        sql.Should().Contain("WHERE NOT EXISTS (SELECT 1 FROM superseding)")
            .And.Contain(BackfillConditionRule.SupersedingLookupSql)
            .And.Contain("SELECT EXISTS (SELECT 1 FROM superseding) AS superseded");
        BackfillConditionRule.SupersedingLookupSql.Should().Contain("(r.evidence->>'analysis_run_id') IS NOT NULL")
            .And.Contain("lower(r.loop_id) = lower(@LoopId) AND r.gate = @Gate AND r.kind = @Kind")
            .And.Contain("r.start_ms = @StartMs OR (r.start_ms < COALESCE(@EndMs, @LastMs) AND COALESCE(r.end_ms, r.last_ms) > @StartMs)");
        // everything else of the live upsert is unchanged: the same conflict target, terminal rule and SOURCE_GAP guard
        sql.Should().Contain("ON CONFLICT (loop_id, gate, kind, start_ms)")
            .And.Contain("analytics.condition_event.state <> 'CLOSED' OR EXCLUDED.state = 'CLOSED'")
            .And.Contain(BackfillConditionRule.LiveUpsertGuard);
        // the recalculation's own insert is not guarded by itself
        ConditionEventStore.UpsertSql.Should().NotContain("superseding");
    }

    [Fact]
    public void Lookup_uses_the_partial_index_of_recalculated_rows_declared_identically_in_the_three_schema_scripts()
    {
        var root = RepoRoot();
        string Index(string path)
        {
            var text = File.ReadAllText(Path.Combine(root, path)).ReplaceLineEndings("\n");
            var at = text.IndexOf("CREATE INDEX IF NOT EXISTS ix_condition_event_recalculated", StringComparison.Ordinal);
            at.Should().BeGreaterThanOrEqualTo(0, $"{path} declares the index");
            return text[at..(text.IndexOf(';', at) + 1)];
        }
        var lab = Index("database/scripts/72_cplm_backfill_recalc.sql");
        lab.Should().Contain("ON analytics.condition_event (lower(loop_id), gate, kind, start_ms)")
            .And.Contain("WHERE (evidence->>'analysis_run_id') IS NOT NULL");
        Index("scripts/cpm-24-backfill-recalc.sql").Should().Be(lab);
        Index("migration/schema/03-traverse_cplm.sql").Should().Be(lab);
        File.ReadAllText(Path.Combine(root, "scripts/cpm-24-backfill-recalc.rollback.sql"))
            .Should().Contain("DROP INDEX IF EXISTS analytics.ix_condition_event_recalculated;");
    }

    [Fact]
    public void Open_live_row_blocking_a_recalculated_condition_logs_a_warning_and_is_counted()
    {
        var log = new ListLog();
        var writer = new BackfillConditionWriter(log);
        var incoming = new IncomingCondition(Loop, "G10", "LIMIT_HIGH", "CLOSED", T0, TEnd, "LEFT_LIMIT", Run);
        var open = new StoredCondition(Loop, GapTo, GapTo + 30 * Min, null, "UPDATE", "", null);

        var d = BackfillConditionRule.Decide(incoming, new[] { new StoredCondition(Loop, T0, T0 + 10 * Min, T0 + 10 * Min, "CLOSED", "SOURCE_GAP", null), open });
        d.Action.Should().Be(BackfillConditionAction.Skip);
        d.BlockedBy.Should().Be(open);
        writer.Report(d, incoming);

        writer.BlockedByOpenCount.Should().Be(1);
        var line = log.Lines.Should().ContainSingle(l => l.Level == LogLevel.Warning).Subject.Text;
        line.Should().Contain(Loop).And.Contain("G10").And.Contain("LIMIT_HIGH")
            .And.Contain(At(T0)).And.Contain(At(TEnd))               // the recalculated span
            .And.Contain(At(GapTo)).And.Contain(At(GapTo + 30 * Min)); // the open live span (start, last sample)
    }

    /// <summary>A time as the log formatter writes it (invariant culture).</summary>
    private static string At(long ms) => string.Format(CultureInfo.InvariantCulture, "{0}", DateTimeOffset.FromUnixTimeMilliseconds(ms));

    [Fact]
    public void Same_start_still_open_live_blocks_with_a_warning_too()
    {
        var log = new ListLog();
        var writer = new BackfillConditionWriter(log);
        var incoming = new IncomingCondition(Loop, "G11", "FREEZE", "CLOSED", T0, TEnd, "PV_MOVED", Run);
        var open = new StoredCondition(Loop, T0, T0 + 30 * Min, null, "OPEN", "", null);
        var d = BackfillConditionRule.Decide(incoming, new[] { open });
        d.BlockedBy.Should().Be(open);
        writer.Report(d, incoming);
        writer.BlockedByOpenCount.Should().Be(1);
        log.Lines.Should().Contain(l => l.Level == LogLevel.Warning);
    }

    [Fact]
    public void Complete_live_rows_are_not_warnings()
    {
        var log = new ListLog();
        var writer = new BackfillConditionWriter(log);
        var incoming = new IncomingCondition(Loop, "G10", "LIMIT_HIGH", "CLOSED", T0, TEnd, "LEFT_LIMIT", Run);
        // the same condition already recorded live (the common case in a run): Debug only
        writer.Report(BackfillConditionRule.Decide(incoming, new[] { new StoredCondition(Loop, T0, TEnd, TEnd, "CLOSED", "LEFT_LIMIT", null) }), incoming);
        // a complete live condition from an earlier start overlapping it: Information (visible, not counted as blocked-by-open)
        writer.Report(BackfillConditionRule.Decide(incoming, new[] { new StoredCondition(Loop, T0 - 20 * Min, T0 + 5 * Min, T0 + 5 * Min, "CLOSED", "LEFT_LIMIT", null) }), incoming);

        writer.BlockedByOpenCount.Should().Be(0);
        log.Lines.Should().NotContain(l => l.Level >= LogLevel.Warning);
        log.Lines.Should().ContainSingle(l => l.Level == LogLevel.Information && l.Text.Contains("NOT stored"));
    }

    [Fact]
    public void Superseded_live_condition_is_counted()
    {
        var log = new ListLog();
        var writer = new BackfillConditionWriter(log);
        var row = ConditionEventStore.Parse(BackfillConditionJson.Make(Loop, "CLOSED", GapTo, TEnd, TEnd, "LEFT_LIMIT", null, null))!;
        writer.NoteLiveSuperseded(row);
        writer.NoteLiveSuperseded(row);
        writer.LiveSupersededCount.Should().Be(2);
        log.Lines.Should().Contain(l => l.Level == LogLevel.Information && l.Text.Contains("live condition superseded by recalculation"));
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "database", "scripts", "72_cplm_backfill_recalc.sql")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repository root not found above " + AppContext.BaseDirectory);
    }
}
