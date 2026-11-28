// CHG-233 (data-gap backfill, Task 3.3): a recalculated gate result (purpose BACKFILL, calculation_source flink) is
// mapped by cplm-api onto the LIVE / flink row of its window, in one transaction:
//   no LIVE row                                  -> inserted as LIVE / flink with the job's hash and run id;
//   incomplete (INSUFFICIENT_DATA) or the run is RECALCULATE_ALL, and at least the stored sample count
//                                                -> replaced in place (row id kept; the row takes the job's bundle
//                                                   hash - controller ruling, fix round 1), old version copied to
//                                                   analytics.cplm_gate_result_revision first;
//   the row already carries this run's id, or another row holds the job's hash -> skipped;
//   otherwise                                    -> skipped, nothing written.
// BackfillGateUpsertTests needs the traverse_cplm database with database/scripts/72_cplm_backfill_recalc.sql applied
// (CPLM_TEST_DB, Port=5436 on the lab PC): tagged "Db", never run by the build lanes. Rows are tagged and removed.
// BackfillGateUpsertWireTests needs no database.
using System.Text.Json;
using Dapper;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Traverse.CplmApi.BackgroundServices;
using Traverse.CplmApi.Services.Backfill;
using Xunit;

namespace Traverse.CplmApi.Tests.Backfill;

[Trait("Category", "Db")]
public sealed class BackfillGateUpsertTests : IAsyncLifetime
{
    private const string Loop = "ZZ_BACKFILL_UPSERT_TEST_LOOP";
    private static readonly DateTime End = new(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Start = End.AddHours(-12);
    private static readonly DateTimeOffset StoredAt = new(2026, 11, 28, 10, 15, 0, TimeSpan.Zero);
    private readonly Guid _run = Guid.NewGuid();
    private NpgsqlDataSource _db = null!;
    private BackfillGateWriter _writer = null!;

    public Task InitializeAsync()
    {
        _db = NpgsqlDataSource.Create(TestDb.ConnectionString());
        _writer = new BackfillGateWriter(NullLogger.Instance, new BackfillGateStats(), () => StoredAt);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await using (var conn = await _db.OpenConnectionAsync())
        {
            await conn.ExecuteAsync("DELETE FROM analytics.cplm_gate_results WHERE loop_id = @Loop", new { Loop });
            await conn.ExecuteAsync("DELETE FROM analytics.cplm_gate_result_revision WHERE loop_id = @Loop", new { Loop });
            await conn.ExecuteAsync("DELETE FROM analytics.analysis_run WHERE analysis_run_id = @run", new { run = _run });
        }
        await _db.DisposeAsync();
    }

    private string Message(int samples, string diagnosis, string bundle = "profile:job") =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["loop_id"] = Loop, ["window_kind"] = "12h",
            ["windowStartMs"] = new DateTimeOffset(Start).ToUnixTimeMilliseconds(),
            ["windowEndMs"] = new DateTimeOffset(End).ToUnixTimeMilliseconds(),
            ["sample_count"] = samples, ["diagnosis"] = diagnosis, ["severity"] = "LOW", ["confidence"] = 0.5,
            ["purpose"] = "BACKFILL", ["calculation_source"] = "flink", ["bundle_hash"] = bundle,
            ["analysis_run_id"] = _run.ToString(), ["result_revision"] = 1, ["gates"] = new { G0 = "PASS" },
        });

    private Task<BackfillGateAction> Persist(string json) =>
        _writer.PersistAsync(_db, JsonDocument.Parse(json).RootElement, Loop, json, CancellationToken.None);

    private async Task<long> SeedGate(string diagnosis, int samples, string bundle = "profile:live",
        string purpose = "LIVE", string source = "flink", string payload = """{"warming_up":true}""", DateTime? createdAt = null)
    {
        await using var conn = await _db.OpenConnectionAsync();
        return await conn.ExecuteScalarAsync<long>("""
            INSERT INTO analytics.cplm_gate_results
                (loop_id, window_kind, window_start, window_end, sample_count, diagnosis, payload, source, bundle_hash, purpose, created_at)
            VALUES (@Loop, '12h', @Start, @End, @samples, @diagnosis, @payload::jsonb, @source, @bundle, @purpose,
                    COALESCE(@createdAt::timestamptz, NOW()))
            RETURNING id
            """, new { Loop, Start, End, samples, diagnosis, payload, source, bundle, purpose, createdAt });
    }

    private async Task SeedRun(string mode)
    {
        await using var conn = await _db.OpenConnectionAsync();
        await conn.ExecuteAsync("""
            INSERT INTO analytics.analysis_run (analysis_run_id, loop_id, purpose, state, manifest)
            VALUES (@run, '*', 'BACKFILL', 'RUNNING', jsonb_build_object('mode', @mode::text))
            """, new { run = _run, mode });
    }

    private async Task<List<dynamic>> LiveRows()
    {
        await using var conn = await _db.OpenConnectionAsync();
        return (await conn.QueryAsync("""
            SELECT id, sample_count, diagnosis, bundle_hash, purpose, source, analysis_run_id, result_revision,
                   payload->>'recalculated_at' AS recalculated_at
            FROM analytics.cplm_gate_results WHERE loop_id = @Loop AND purpose = 'LIVE' ORDER BY id
            """, new { Loop })).ToList();
    }

    private async Task<List<dynamic>> Revisions()
    {
        await using var conn = await _db.OpenConnectionAsync();
        return (await conn.QueryAsync("""
            SELECT window_kind, window_end, old_diagnosis, old_sample_count, old_bundle_hash,
                   old_payload->>'warming_up' AS old_warming_up, analysis_run_id
            FROM analytics.cplm_gate_result_revision WHERE loop_id = @Loop ORDER BY revision_id
            """, new { Loop })).ToList();
    }

    [Fact]
    public async Task Missing_live_row_is_inserted_as_live_with_run_id()
    {
        // a REPLAY row of the same window is not the LIVE row and stays as it was
        await SeedGate("NO_CALL", 7000, purpose: "REPLAY", source: "flink-replay");

        (await Persist(Message(8640, "NO_CALL"))).Should().Be(BackfillGateAction.Insert);

        var rows = await LiveRows();
        rows.Should().HaveCount(1);
        var r = rows[0];
        ((string)r.purpose).Should().Be("LIVE");
        ((string)r.source).Should().Be("flink");
        ((string)r.bundle_hash).Should().Be("profile:job", "a missing window takes the job's configuration hash");
        ((Guid)r.analysis_run_id).Should().Be(_run);
        ((int)r.sample_count).Should().Be(8640);
        ((string)r.recalculated_at).Should().Be("2026-11-28T10:15:00.000Z");
        (await Revisions()).Should().BeEmpty();
        await using var conn = await _db.OpenConnectionAsync();
        (await conn.ExecuteScalarAsync<int>("SELECT count(*) FROM analytics.cplm_gate_results WHERE loop_id = @Loop AND purpose = 'REPLAY' AND sample_count = 7000",
            new { Loop })).Should().Be(1);
    }

    [Fact]
    public async Task Incomplete_live_row_is_replaced_in_place_and_revision_kept()
    {
        var id = await SeedGate("INSUFFICIENT_DATA", 4000);

        (await Persist(Message(8640, "NO_CALL"))).Should().Be(BackfillGateAction.Replace);

        var rows = await LiveRows();
        rows.Should().HaveCount(1, "the row is replaced in place, never duplicated");
        var r = rows[0];
        ((long)r.id).Should().Be(id);
        ((string)r.bundle_hash).Should().Be("profile:job", "the row takes the hash it was recalculated under (ruling I2)");
        ((int)r.result_revision).Should().Be(1, "the job's result_revision, as the live upsert writes it - never bumped");
        ((string)r.diagnosis).Should().Be("NO_CALL");
        ((int)r.sample_count).Should().Be(8640);
        ((string)r.purpose).Should().Be("LIVE");
        ((string)r.source).Should().Be("flink");
        ((Guid)r.analysis_run_id).Should().Be(_run);
        ((string)r.recalculated_at).Should().Be("2026-11-28T10:15:00.000Z");

        var revisions = await Revisions();
        revisions.Should().HaveCount(1);
        var v = revisions[0];
        ((string)v.window_kind).Should().Be("12h");
        ((DateTime)v.window_end).ToUniversalTime().Should().Be(End);
        ((string)v.old_diagnosis).Should().Be("INSUFFICIENT_DATA");
        ((int)v.old_sample_count).Should().Be(4000);
        ((string)v.old_bundle_hash).Should().Be("profile:live", "the previous hash is kept on record");
        ((string)v.old_warming_up).Should().Be("true", "the old payload is kept whole");
        ((Guid)v.analysis_run_id).Should().Be(_run);
    }

    [Fact]
    public async Task Complete_live_row_is_left_alone_in_fill_gaps_mode()
    {
        // no analysis_run row: a missing mode is FILL_GAPS
        await SeedGate("NO_CALL", 100);

        (await Persist(Message(8640, "SUSPECTED_OSCILLATION"))).Should().Be(BackfillGateAction.Skip);

        dynamic r = (await LiveRows()).Should().ContainSingle().Subject;
        ((string)r.diagnosis).Should().Be("NO_CALL");
        ((int)r.sample_count).Should().Be(100);
        ((object?)r.analysis_run_id).Should().BeNull();
        ((object?)r.recalculated_at).Should().BeNull();
        (await Revisions()).Should().BeEmpty();
    }

    [Fact]
    public async Task Lower_sample_count_never_replaces()
    {
        await SeedRun(BackfillGateRule.RecalculateAll);
        await SeedGate("INSUFFICIENT_DATA", 5000);

        (await Persist(Message(4999, "NO_CALL"))).Should().Be(BackfillGateAction.Skip);

        dynamic r = (await LiveRows()).Should().ContainSingle().Subject;
        ((string)r.diagnosis).Should().Be("INSUFFICIENT_DATA");
        ((int)r.sample_count).Should().Be(5000);
        (await Revisions()).Should().BeEmpty("no revision is written when nothing is replaced");
    }

    [Fact]
    public async Task Recalculate_all_replaces_complete_row_with_revision()
    {
        await SeedRun(BackfillGateRule.RecalculateAll);
        var id = await SeedGate("NO_CALL", 8000, payload: "{}");

        (await Persist(Message(8640, "SUSPECTED_OSCILLATION"))).Should().Be(BackfillGateAction.Replace);

        dynamic r = (await LiveRows()).Should().ContainSingle().Subject;
        ((long)r.id).Should().Be(id);
        ((string)r.diagnosis).Should().Be("SUSPECTED_OSCILLATION");
        ((string)r.bundle_hash).Should().Be("profile:job");
        dynamic v = (await Revisions()).Should().ContainSingle().Subject;
        ((string)v.old_diagnosis).Should().Be("NO_CALL");
        ((int)v.old_sample_count).Should().Be(8000);
        ((string)v.old_bundle_hash).Should().Be("profile:live");
    }

    [Fact]
    public async Task Redelivered_backfill_row_writes_no_second_revision()
    {
        await SeedRun(BackfillGateRule.RecalculateAll);
        await SeedGate("NO_CALL", 8000, payload: "{}");
        var message = Message(8640, "SUSPECTED_OSCILLATION");

        (await Persist(message)).Should().Be(BackfillGateAction.Replace);
        (await Persist(message)).Should().Be(BackfillGateAction.Skip, "the row already carries this run's id");

        dynamic r = (await LiveRows()).Should().ContainSingle().Subject;
        ((int)r.result_revision).Should().Be(1);
        ((Guid)r.analysis_run_id).Should().Be(_run);
        (await Revisions()).Should().ContainSingle("one replacement, one revision");
    }

    [Fact]
    public async Task Replace_is_skipped_when_another_row_already_holds_the_job_hash()
    {
        // the window has two LIVE rows: an older one under the job's hash and the newest (the one found) under another
        await SeedGate("NO_CALL", 6000, bundle: "profile:job", payload: "{}", createdAt: StoredAt.UtcDateTime.AddHours(-2));
        var newest = await SeedGate("INSUFFICIENT_DATA", 4000, createdAt: StoredAt.UtcDateTime.AddHours(-1));

        (await Persist(Message(8640, "NO_CALL"))).Should().Be(BackfillGateAction.Skip, "the update would land on the other row's key");

        var rows = await LiveRows();
        rows.Should().HaveCount(2);
        dynamic found = rows.Single(x => (long)((dynamic)x).id == newest);
        ((string)found.diagnosis).Should().Be("INSUFFICIENT_DATA");
        ((string)found.bundle_hash).Should().Be("profile:live");
        (await Revisions()).Should().BeEmpty();
    }
}

/// <summary>The wire side of Task 3.3: no database.</summary>
public sealed class BackfillGateUpsertWireTests
{
    [Fact]
    public void Event_frames_ignore_backfill_rows()
    {
        // episodes follow live results in arrival order; a recalculated row must never open or close one
        var backfill = JsonDocument.Parse("""
            {"loop_id":"FIC-101","purpose":"BACKFILL","calculation_source":"flink","diagnosis":"SUSPECTED_OSCILLATION",
             "windowStartMs":1763596800000,"windowEndMs":1763640000000,"sample_count":8640}
            """).RootElement;
        CplmEventFrameService.ParseVerdict(backfill).Should().BeNull();

        var live = JsonDocument.Parse("""
            {"loop_id":"FIC-101","purpose":"LIVE","calculation_source":"flink","diagnosis":"SUSPECTED_OSCILLATION",
             "windowStartMs":1763596800000,"windowEndMs":1763640000000,"sample_count":8640}
            """).RootElement;
        CplmEventFrameService.ParseVerdict(live).Should().NotBeNull("the same row as LIVE is applied");
    }
}

/// <summary>
/// CHG-238 (replaces fix round 1, I3): a transient database error (outage, timeout, deadlock) is passed on, so the result
/// consumer seeks back and retries the row - never counted lost. A row the database refuses for good is logged, counted and
/// never thrown (the offset advances deliberately). No database: the data source points at a closed local port.
/// </summary>
public sealed class BackfillGateFailureTests
{
    private const string Unreachable = "Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Timeout=1;Pooling=false";
    private static readonly Guid Run = Guid.Parse("6f1d2c3b-0000-4000-8000-000000000233");
    private const string Json = """
        {"loop_id":"FIC-101","window_kind":"12h","windowStartMs":1763596800000,"windowEndMs":1763640000000,"sample_count":8640,
         "diagnosis":"NO_CALL","purpose":"BACKFILL","calculation_source":"flink","bundle_hash":"profile:job",
         "analysis_run_id":"6f1d2c3b-0000-4000-8000-000000000233"}
        """;

    [Fact]
    public async Task backfill_row_is_retried_not_dropped_on_transient_error()
    {
        var stats = new BackfillGateStats();
        var writer = new BackfillGateWriter(NullLogger.Instance, stats);
        await using var db = NpgsqlDataSource.Create(Unreachable);

        var act = () => writer.PersistAsync(db, JsonDocument.Parse(Json).RootElement, "FIC-101", Json, CancellationToken.None);

        (await act.Should().ThrowAsync<NpgsqlException>("the consumer must read the row again")).Which.IsTransient.Should().BeTrue();
        stats.Failed.Should().Be(0, "an outage is not a refused row");
        (stats.Inserted + stats.Replaced + stats.Skipped).Should().Be(0);
        stats.LastFailure.Should().BeNull();
    }

    [Fact]
    public async Task A_row_the_database_refuses_for_good_is_counted_and_never_thrown()
    {
        var stats = new BackfillGateStats();
        var writer = new BackfillGateWriter(NullLogger.Instance, stats);
        Func<CancellationToken, ValueTask<NpgsqlConnection>> open = _ =>
            throw new PostgresException("insert or update violates foreign key constraint", "ERROR", "ERROR", "23503");

        var action = await writer.PersistAsync(open, JsonDocument.Parse(Json).RootElement, "FIC-101", Json, CancellationToken.None);

        action.Should().Be(BackfillGateAction.Failed);
        stats.Failed.Should().Be(1);
        (stats.Inserted + stats.Replaced + stats.Skipped).Should().Be(0);
        stats.LastRunId.Should().Be(Run);
        stats.LastFailureUtc.Should().NotBeNull();
        stats.LastFailure.Should().Contain("FIC-101").And.Contain("12h").And.Contain("2025-11-20T12:00:00").And.Contain("23503");
    }

    [Fact]
    public async Task Shutdown_cancellation_is_passed_on_and_not_counted()
    {
        var stats = new BackfillGateStats();
        var writer = new BackfillGateWriter(NullLogger.Instance, stats);
        await using var db = NpgsqlDataSource.Create(Unreachable);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => writer.PersistAsync(db, JsonDocument.Parse(Json).RootElement, "FIC-101", Json, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>("the offset is not stored; the message comes again after the restart");
        stats.Failed.Should().Be(0);
    }

    [Fact]
    public async Task Another_error_during_shutdown_is_passed_on_and_not_counted()
    {
        // CHG-233 (Task 3.3 re-review minor): stopping can surface as an I/O error rather than a cancellation; counting it
        // Failed would advance the offset and lose the row
        var stats = new BackfillGateStats();
        var writer = new BackfillGateWriter(NullLogger.Instance, stats);
        using var cts = new CancellationTokenSource();
        Func<CancellationToken, ValueTask<NpgsqlConnection>> open = _ =>
        {
            cts.Cancel();
            throw new IOException("connection reset while the service stops");
        };

        var act = () => writer.PersistAsync(open, JsonDocument.Parse(Json).RootElement, "FIC-101", Json, cts.Token);

        await act.Should().ThrowAsync<IOException>("the offset is not stored; the message comes again after the restart");
        stats.Failed.Should().Be(0);
        (stats.Inserted + stats.Replaced + stats.Skipped).Should().Be(0);
    }
}

/// <summary>Decision 2: a replaced result is kept on record 90 days. Needs the database (tagged "Db").</summary>
[Trait("Category", "Db")]
public sealed class BackfillRevisionRetentionTests : IAsyncLifetime
{
    private const string Loop = "ZZ_BACKFILL_REVISION_RETENTION_LOOP";
    private NpgsqlDataSource _db = null!;

    public Task InitializeAsync() { _db = NpgsqlDataSource.Create(TestDb.ConnectionString()); return Task.CompletedTask; }

    public async Task DisposeAsync()
    {
        await using (var conn = await _db.OpenConnectionAsync())
            await conn.ExecuteAsync("DELETE FROM analytics.cplm_gate_result_revision WHERE loop_id = @Loop", new { Loop });
        await _db.DisposeAsync();
    }

    [Fact]
    public async Task Revisions_older_than_90_days_are_deleted()
    {
        var now = DateTime.UtcNow;
        await using (var conn = await _db.OpenConnectionAsync())
            await conn.ExecuteAsync("""
                INSERT INTO analytics.cplm_gate_result_revision (loop_id, window_kind, window_end, old_diagnosis, replaced_at)
                VALUES (@Loop, '12h', @old, 'INSUFFICIENT_DATA', @old), (@Loop, '12h', @recent, 'INSUFFICIENT_DATA', @recent)
                """, new { Loop, old = now.AddDays(-91), recent = now.AddDays(-89) });

        (await BackfillGateWriter.PruneRevisionsAsync(_db, now, CancellationToken.None)).Should().BeGreaterThanOrEqualTo(1);

        await using var check = await _db.OpenConnectionAsync();
        (await check.ExecuteScalarAsync<int>("SELECT count(*) FROM analytics.cplm_gate_result_revision WHERE loop_id = @Loop", new { Loop }))
            .Should().Be(1, "the 89-day-old revision stays");
    }
}
