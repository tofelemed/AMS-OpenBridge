// CHG-235 (data-gap backfill, Task 4.1): the episode rebuild against the real analytics tables - official gate rows (newest
// per window, a recalculated row's payload saying BACKFILL), cplm_event_frames with a user action, and the run's
// episodes_state on analysis_run. Needs the traverse_cplm database with scripts 60-63 and 72 (CPLM_TEST_DB, Port=5436 on the
// lab PC): tagged "Db", never run by the build lanes. Rows are tagged by loop id / run id and removed. Task 4.1b adds the
// RECALCULATE_ALL case (the delete's user-action guard, the episodes_deleted / episodes_kept_user_actions manifest keys) and,
// in fix round 1, two two-connection tests: a loop note linked while the rebuild deletes is never silently unlinked.
using System.Text.Json;
using Dapper;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Traverse.CplmApi.Data;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Backfill;
using Xunit;

namespace Traverse.CplmApi.Tests.Backfill;

[Trait("Category", "Db")]
public sealed class BackfillEpisodeRebuilderDbTests : IAsyncLifetime
{
    private const string Loop = "ZZ_BACKFILL_EPISODE_LOOP";
    private const string Kind = "4h";
    private static readonly DateTime T0 = new(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc);
    private readonly Guid _run = Guid.NewGuid();
    private readonly Guid _backfill = Guid.NewGuid();
    private NpgsqlDataSource _db = null!;

    public Task InitializeAsync() { _db = NpgsqlDataSource.Create(TestDb.ConnectionString()); return Task.CompletedTask; }

    public async Task DisposeAsync()
    {
        await using (var conn = await _db.OpenConnectionAsync())
        {
            await conn.ExecuteAsync("DELETE FROM analytics.investigation_reference WHERE loop_id = @Loop", new { Loop });
            await conn.ExecuteAsync("DELETE FROM analytics.cplm_event_frames WHERE loop_id = @Loop", new { Loop });   // actions cascade
            await conn.ExecuteAsync("DELETE FROM analytics.cplm_gate_results WHERE loop_id = @Loop", new { Loop });
            await conn.ExecuteAsync("DELETE FROM analytics.analysis_run WHERE analysis_run_id = @run", new { run = _run });
        }
        await _db.DisposeAsync();
    }

    private static DateTime M(int i) => T0.AddMinutes(15 * i);
    private static long Ms(DateTime t) => new DateTimeOffset(t).ToUnixTimeMilliseconds();

    private static string Payload(int i, string diagnosis, string purpose, Guid? run) => JsonSerializer.Serialize(new Dictionary<string, object?>
    {
        ["loop_id"] = Loop, ["window_kind"] = Kind, ["diagnosis"] = diagnosis, ["confidence"] = 0.8, ["severity"] = "HIGH",
        ["windowStartMs"] = Ms(M(i).AddHours(-4)), ["windowEndMs"] = Ms(M(i)), ["qualified_support_ms"] = 4L * 3600 * 1000,
        ["recovery_support_s"] = 3600, ["result_revision"] = 1, ["purpose"] = purpose, ["calculation_source"] = "flink",
        ["analysis_run_id"] = run?.ToString(),
        ["op_travel"] = 10.0,   // CHG-422: the windows move the valve (a valve recovery needs it)
    });

    private async Task Row(NpgsqlConnection conn, int i, string diagnosis, Guid? run = null)
    {
        await conn.ExecuteAsync("""
            INSERT INTO analytics.cplm_gate_results
                (loop_id, window_kind, window_start, window_end, sample_count, diagnosis, payload, source, bundle_hash, purpose, analysis_run_id)
            VALUES (@Loop, @Kind, @start, @end, 100, @diagnosis, @payload::jsonb, 'flink', 'profile:live', 'LIVE', @run)
            """, new { Loop, Kind, start = M(i).AddHours(-4), end = M(i), diagnosis,
                       payload = Payload(i, diagnosis, run is null ? "LIVE" : "BACKFILL", run), run });
    }

    private static GateVerdict V(int i, string diagnosis) =>
        new(Loop, Kind, diagnosis, 0.8, "HIGH", M(i).AddHours(-4), M(i), 4L * 3600 * 1000, 3600, 1, null, null, OpTravel: 10.0);

    [Fact]
    public async Task Split_keeps_the_id_and_the_action_row_on_the_part_holding_it_and_runs_once()
    {
        // live: stiction M0..M3, the gap M4..M7 incomplete, stiction M8..M9 -> one open episode, shelved after the gap
        var original = Enumerable.Range(0, 4).Select(i => V(i, "CONFIRMED_STICTION"))
            .Concat(Enumerable.Range(4, 4).Select(i => V(i, "INSUFFICIENT_DATA")))
            .Concat(Enumerable.Range(8, 2).Select(i => V(i, "CONFIRMED_STICTION")));
        var live = BackfillEpisodePlanner.Replay(original, EventFrameLifecycle.FamilyChangeWindows).Single().State;
        long id;
        await using (var conn = await _db.OpenConnectionAsync())
        {
            for (var i = 0; i < 10; i++)
                if (i is >= 4 and <= 7) await Row(conn, i, i == 4 ? "NO_CALL" : "CONFIRMED_STICTION", _run);   // recalculated
                else await Row(conn, i, "CONFIRMED_STICTION");
            id = await conn.ExecuteScalarAsync<long>("""
                INSERT INTO analytics.cplm_event_frames (loop_id, window_kind, family, opened_at, peak_diagnosis, peak_confidence,
                    last_diagnosis, last_confidence, severity, window_count, qualified_support_ms, support_until, shelf_state, shelved_by,
                    shelved_at, shelve_until, shelve_reason)
                VALUES (@Loop, @Kind, @Family, @OpenedAt, @PeakDiagnosis, @PeakConfidence, @LastDiagnosis, @LastConfidence, @Severity,
                    @WindowCount, @QualifiedSupportMs, @SupportUntil, 'SHELVED', 'op', @shelvedAt, @shelvedAt + interval '8 hours', 'valve work')
                RETURNING id
                """, new { Loop, Kind, live.Family, live.OpenedAt, live.PeakDiagnosis, live.PeakConfidence, live.LastDiagnosis, live.LastConfidence,
                           live.Severity, live.WindowCount, live.QualifiedSupportMs, live.SupportUntil, shelvedAt = M(9).AddMinutes(5) });
            await conn.ExecuteAsync("""
                INSERT INTO analytics.cplm_event_actions (event_id, action, actor, at, until, reason)
                VALUES (@id, 'SHELVED', 'op', @at, @at + interval '8 hours', 'valve work')
                """, new { id, at = M(9).AddMinutes(5) });
            await conn.ExecuteAsync("""
                INSERT INTO analytics.analysis_run (analysis_run_id, loop_id, purpose, state, manifest)
                VALUES (@run, 'backfill:' || @bf, 'BACKFILL', 'FINISHED',
                        jsonb_build_object('backfill_id', @bf, 'mode', 'FILL_GAPS', 'first_mark_ms', @first::bigint, 'last_mark_ms', @last::bigint,
                                           'recalc_closed', 'true'))
                """, new { run = _run, bf = _backfill.ToString(), first = Ms(M(4)), last = Ms(M(7)) });
        }
        var store = new BackfillEpisodeStore(_db, NullLogger<BackfillEpisodeStore>.Instance);
        var clock = DateTimeOffset.UtcNow;
        var gate = new EpisodeWriteGate(() => clock);
        clock += EpisodeWriteGate.SettleAfter;                      // no live result since the start: nothing flows for the test loop
        var rebuilder = new BackfillEpisodeRebuilder(store, gate, NullLogger.Instance, EventFrameLifecycle.FamilyChangeWindows);

        // only this backfill: a pass over every pending one could rebuild a real backfill of the lab database
        await store.MarkPendingAsync(_backfill, CancellationToken.None);
        var work = (await store.PendingAsync(CancellationToken.None)).Single(w => w.BackfillId == _backfill);
        (work.Mode, work.FirstMarkMs, work.LastMarkMs).Should().Be(("FILL_GAPS", Ms(M(4)), Ms(M(7))));
        work.RunIds.Should().Equal(_run);
        var outcome = await rebuilder.RebuildAsync(work, CancellationToken.None);
        outcome.Should().Be(new BackfillEpisodeOutcome(Created: 1, Extended: 1, Closed: 0, Left: 0, Deferred: 0));
        await store.MarkRebuiltAsync(_backfill, "DONE", outcome, CancellationToken.None);

        var episodes = await store.EpisodesAsync(Loop, Kind, T0.AddDays(-1), CancellationToken.None);
        episodes.Should().HaveCount(2);
        var kept = episodes.Single(e => e.Id == id);
        (kept.State.OpenedAt, kept.State.ClosedAt, kept.HasActions).Should().Be((M(5), (DateTime?)null, true));
        var cut = episodes.Single(e => e.Id != id);
        (cut.State.OpenedAt, cut.State.ClosedAt, cut.HasActions).Should().Be((M(0), (DateTime?)M(4), false));
        await using (var conn = await _db.OpenConnectionAsync())
        {
            (await conn.ExecuteScalarAsync<long>("SELECT count(*) FROM analytics.cplm_event_actions WHERE event_id = @id", new { id }))
                .Should().Be(1, "the action stays with the id");
            (await conn.ExecuteScalarAsync<string>("SELECT shelf_state FROM analytics.cplm_event_frames WHERE id = @id", new { id }))
                .Should().Be("SHELVED");
            (await conn.ExecuteScalarAsync<string>("SELECT manifest->>'episodes_state' FROM analytics.analysis_run WHERE analysis_run_id = @run", new { run = _run }))
                .Should().Be("DONE");
        }

        await store.MarkPendingAsync(_backfill, CancellationToken.None);
        (await store.PendingAsync(CancellationToken.None)).Should().NotContain(w => w.BackfillId == _backfill, "a rebuilt backfill is not marked again");
        var again = new BackfillEpisodeRebuilder(store, gate, NullLogger.Instance, EventFrameLifecycle.FamilyChangeWindows);
        (await again.RebuildAsync(new BackfillEpisodeWork(_backfill, "FILL_GAPS", new[] { _run }, Ms(M(4)), Ms(M(7))), CancellationToken.None))
            .Should().Be(new BackfillEpisodeOutcome(0, 0, 0, 0, 0), "a second rebuild changes nothing");
        (await store.EpisodesAsync(Loop, Kind, T0.AddDays(-1), CancellationToken.None)).Should().Equal(episodes);
    }

    private async Task<long> Episode(NpgsqlConnection conn, string family, int opened, int? closed)
    {
        return await conn.ExecuteScalarAsync<long>("""
            INSERT INTO analytics.cplm_event_frames (loop_id, window_kind, family, opened_at, closed_at, peak_diagnosis, peak_confidence,
                severity, window_count, condition_state, qualified_support_ms, support_until, close_reason)
            VALUES (@Loop, @Kind, @family, @opened, @closed::timestamptz, 'CONFIRMED_' || @family, 0.8, 'HIGH', 1,
                    CASE WHEN @closed::timestamptz IS NULL THEN 'OPEN' ELSE 'CLOSED' END, 14400000, COALESCE(@closed::timestamptz, @opened::timestamptz),
                    CASE WHEN @closed::timestamptz IS NULL THEN NULL ELSE 'RECOVERED' END)
            RETURNING id
            """, new { Loop, Kind, family, opened = M(opened), closed = closed is { } c ? M(c) : (DateTime?)null });
    }

    [Fact]
    public async Task Recalculate_all_deletes_the_unsupported_episode_without_actions_and_keeps_the_one_with_them()
    {
        // CHG-235 (Task 4.1b): the recalculated rows M8..M10 say NO_CALL, so neither stored episode is supported any more
        long bare, acted;
        await using (var conn = await _db.OpenConnectionAsync())
        {
            for (var i = 8; i <= 10; i++) await Row(conn, i, "NO_CALL", _run);
            bare = await Episode(conn, "OSCILLATION", 8, 9);
            acted = await Episode(conn, "STICTION", 9, null);
            await conn.ExecuteAsync("""
                INSERT INTO analytics.cplm_event_actions (event_id, action, actor, at, reason) VALUES (@acted, 'ACKNOWLEDGED', 'op', @at, 'seen')
                """, new { acted, at = M(10).AddMinutes(5) });
            await conn.ExecuteAsync("""
                INSERT INTO analytics.analysis_run (analysis_run_id, loop_id, purpose, state, manifest)
                VALUES (@run, 'backfill:' || @bf, 'BACKFILL', 'FINISHED',
                        jsonb_build_object('backfill_id', @bf, 'mode', 'RECALCULATE_ALL', 'first_mark_ms', @first::bigint,
                                           'last_mark_ms', @last::bigint, 'recalc_closed', 'true'))
                """, new { run = _run, bf = _backfill.ToString(), first = Ms(M(8)), last = Ms(M(10)) });
        }
        var store = new BackfillEpisodeStore(_db, NullLogger<BackfillEpisodeStore>.Instance);
        var clock = DateTimeOffset.UtcNow;
        var gate = new EpisodeWriteGate(() => clock);
        clock += EpisodeWriteGate.SettleAfter;
        var stored = await store.EpisodesAsync(Loop, Kind, T0.AddDays(-1), CancellationToken.None);

        // the store locks the episode and re-checks its user actions before deleting (fix 1): one that has them is never deleted
        var wrong = new BackfillEpisodePlan(Array.Empty<EpisodeUpdate>(), Array.Empty<ReplayedEpisode>(), Array.Empty<string>())
        { Deletes = stored.Where(e => e.Id == acted).ToList() };
        await store.Invoking(s => s.ApplyAsync(Loop, Kind, wrong, CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*gained user actions*");

        var rebuilder = new BackfillEpisodeRebuilder(store, gate, NullLogger.Instance, EventFrameLifecycle.FamilyChangeWindows);
        var outcome = await rebuilder.RebuildAsync(new BackfillEpisodeWork(_backfill, "RECALCULATE_ALL", new[] { _run }, Ms(M(8)), Ms(M(10))),
            CancellationToken.None);
        outcome.Should().Be(new BackfillEpisodeOutcome(0, 0, 0, 0, 0, Deleted: 1, KeptUserActions: 1));
        await store.MarkRebuiltAsync(_backfill, "DONE", outcome, CancellationToken.None);

        var after = (await store.EpisodesAsync(Loop, Kind, T0.AddDays(-1), CancellationToken.None)).Should().ContainSingle().Subject;
        (after.Id, after.HasActions, after.State.ClosedAt, after.State.CloseReason)
            .Should().Be((acted, true, (DateTime?)M(9), BackfillEpisodePlanner.NotSupportedReason));
        await using (var conn = await _db.OpenConnectionAsync())
        {
            (await conn.ExecuteScalarAsync<long>("SELECT count(*) FROM analytics.cplm_event_frames WHERE id = @bare", new { bare })).Should().Be(0);
            (await conn.ExecuteScalarAsync<long>("SELECT count(*) FROM analytics.cplm_event_actions WHERE event_id = @acted", new { acted })).Should().Be(1);
            var counts = await conn.QuerySingleAsync<(string Deleted, string Kept)>("""
                SELECT manifest->>'episodes_deleted', manifest->>'episodes_kept_user_actions' FROM analytics.analysis_run WHERE analysis_run_id = @run
                """, new { run = _run });
            counts.Should().Be(("1", "1"));
        }
    }

    // ── CHG-235 (Task 4.1b fix 1): a loop note linked to an episode while a rebuild deletes it is never silently unlinked ──

    private const string LinkNote = "INSERT INTO analytics.investigation_reference (ref_id, loop_id, event_id) VALUES (@refId, @Loop, @eventId)";

    /// <summary>Waits (up to 10 s) until a statement containing <paramref name="fragment"/> waits on a lock in this database;
    /// fails when <paramref name="pending"/> finishes first or nothing waits.</summary>
    private async Task WaitUntilBlockedAsync(Task pending, string fragment)
    {
        await using var conn = await _db.OpenConnectionAsync();
        for (var i = 0; i < 100 && !pending.IsCompleted; i++)
        {
            if (await conn.ExecuteScalarAsync<bool>("""
                    SELECT EXISTS (SELECT 1 FROM pg_stat_activity
                                   WHERE datname = current_database() AND wait_event_type = 'Lock' AND query LIKE '%' || @fragment || '%')
                    """, new { fragment })) return;
            await Task.Delay(100);
        }
        pending.IsCompleted.Should().BeFalse("the statement must wait for the other transaction's lock");
        false.Should().BeTrue($"no statement containing '{fragment}' waited on a lock within 10 s");
    }

    [Fact]
    public async Task Link_saved_while_the_rebuild_deletes_keeps_the_episode_and_the_link()
    {
        // the note's transaction links first (its foreign-key check holds FOR KEY SHARE on the episode row) and commits only
        // after the rebuild's delete has started: LockForDelete waits for it, ActedOn then sees the link, and the rebuild rolls
        // back - the link is not set to NULL and the episode stays
        long bare;
        await using (var conn = await _db.OpenConnectionAsync()) bare = await Episode(conn, "OSCILLATION", 8, 9);
        var store = new BackfillEpisodeStore(_db, NullLogger<BackfillEpisodeStore>.Instance);
        var stored = (await store.EpisodesAsync(Loop, Kind, T0.AddDays(-1), CancellationToken.None)).Single(e => e.Id == bare);
        stored.HasActions.Should().BeFalse("the link is not committed when the rebuild reads");
        var plan = new BackfillEpisodePlan(Array.Empty<EpisodeUpdate>(), Array.Empty<ReplayedEpisode>(), Array.Empty<string>()) { Deletes = new[] { stored } };

        var refId = Guid.NewGuid();
        await using var linker = await _db.OpenConnectionAsync();
        await using var linking = await linker.BeginTransactionAsync();
        await linker.ExecuteAsync(LinkNote, new { refId, Loop, eventId = bare }, linking);

        var rebuild = store.ApplyAsync(Loop, Kind, plan, CancellationToken.None);
        await WaitUntilBlockedAsync(rebuild, "FOR UPDATE");
        await linking.CommitAsync();

        Func<Task> act = () => rebuild;
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*gained user actions*");
        await using var check = await _db.OpenConnectionAsync();
        (await check.ExecuteScalarAsync<long?>("SELECT event_id FROM analytics.investigation_reference WHERE ref_id = @refId", new { refId }))
            .Should().Be(bare, "the link survives");
        (await check.ExecuteScalarAsync<long>("SELECT count(*) FROM analytics.cplm_event_frames WHERE id = @bare", new { bare })).Should().Be(1);
    }

    [Fact]
    public async Task Link_saved_after_the_rebuild_locked_fails_visibly()
    {
        // the rebuild locks first (the store's statements, in its order); a note linked meanwhile waits in its foreign-key check
        // and, once the delete commits, fails with a foreign-key error the user sees - it is never stored unlinked
        long bare;
        await using (var conn = await _db.OpenConnectionAsync()) bare = await Episode(conn, "OSCILLATION", 8, 9);
        var ids = new[] { bare };
        await using var rebuild = await _db.OpenConnectionAsync();
        await using var tx = await rebuild.BeginTransactionAsync();
        (await rebuild.QueryAsync<long>(BackfillEpisodeSql.LockForDelete, new { ids, loopId = Loop, windowKind = Kind }, tx)).Should().Equal(bare);
        (await rebuild.QueryAsync<long>(BackfillEpisodeSql.ActedOn, new { ids }, tx)).Should().BeEmpty();

        var refId = Guid.NewGuid();
        await using var linker = await _db.OpenConnectionAsync();
        var link = linker.ExecuteAsync(LinkNote, new { refId, Loop, eventId = bare });
        await WaitUntilBlockedAsync(link, "investigation_reference");
        (await rebuild.ExecuteAsync(BackfillEpisodeSql.Delete, new { id = bare, loopId = Loop, windowKind = Kind }, tx)).Should().Be(1);
        await tx.CommitAsync();

        Func<Task> act = () => link;
        (await act.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation);
        await using var check = await _db.OpenConnectionAsync();
        (await check.ExecuteScalarAsync<long>("SELECT count(*) FROM analytics.investigation_reference WHERE ref_id = @refId", new { refId }))
            .Should().Be(0, "the note was refused, not saved without its episode");
    }
}
