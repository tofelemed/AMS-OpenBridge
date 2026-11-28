// CHG-233 (data-gap backfill, Task 3.5): the recalculated-evidence archive rule end to end on a throwaway PLAIN database
// (fresh install + cpm-10b + cpm-19). Sets are stored the way CplmEvidenceConsumerService stores them; the official LIVE
// gate row of the window is written as BackfillGateWriter leaves it (analysis_run_id = the run) or as a skipped
// recalculation leaves it (still the live row). Tagged "Db": never run by the build lanes (port 5436 on the lab PC).
using System.Text.Json;
using Dapper;
using FluentAssertions;
using Npgsql;
using Traverse.CplmApi.Services;
using Xunit;

namespace Traverse.CplmApi.Tests.Backfill;

public sealed class ArchiveBackfillCplmDb : PlainCplmDb
{
    public ArchiveBackfillCplmDb() : base("cplm_archive_backfill_test") { }

    protected override async Task AfterCpm10bAsync()
    {
        await ApplyAsync(RepoFile("scripts", "cpm-19-evidence-archive.sql"));
        await using var conn = await Db.OpenConnectionAsync();
        await conn.ExecuteAsync(KpiInvalidationCplmDb.Script72Sql());   // analysis_run purpose BACKFILL (the run's mode row)
    }
}

[Trait("Category", "Db")]
public sealed class EvidenceArchiveBackfillDbTests : IClassFixture<ArchiveBackfillCplmDb>, IAsyncLifetime
{
    private const string Loop = "ARCH_BF_FIC100";
    private readonly ArchiveBackfillCplmDb _fx;
    private NpgsqlDataSource Db => _fx.Db;
    private readonly DateTime _end = EvidenceArchiveSeed.BoundaryEnd(3);
    private readonly Guid _set = Guid.NewGuid();
    private readonly Guid _run = Guid.NewGuid();

    public EvidenceArchiveBackfillDbTests(ArchiveBackfillCplmDb fx) => _fx = fx;

    public async Task InitializeAsync()
    {
        await using var conn = await Db.OpenConnectionAsync();
        await conn.ExecuteAsync("""
            DELETE FROM analytics.evidence_manifest; DELETE FROM analytics.evidence_archive_run; DELETE FROM analytics.evidence_archive;
            DELETE FROM analytics.cplm_gate_results WHERE loop_id = 'ARCH_BF_FIC100';
            DELETE FROM analytics.analysis_run WHERE purpose = 'BACKFILL';
            """);
        await EvidenceArchiveSeed.RegisterLoopAsync(Db, Loop, "arch");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    /// <summary>The official LIVE / flink gate row of the window; <paramref name="run"/> = the run that stored it (null = live).</summary>
    private async Task GateRowAsync(Guid? run, string diagnosis = "NO_CALL")
    {
        await using var conn = await Db.OpenConnectionAsync();
        await conn.ExecuteAsync("""
            DELETE FROM analytics.cplm_gate_results WHERE loop_id = @Loop;
            INSERT INTO analytics.cplm_gate_results (loop_id, window_kind, window_end, diagnosis, confidence, purpose, source, payload, analysis_run_id, created_at)
            VALUES (@Loop, '12h', @end, @diagnosis, 0.9, 'LIVE', 'flink', '{}'::jsonb, @run, now())
            """, new { Loop, end = _end, diagnosis, run });
    }

    /// <summary>The run's analysis_run row with its mode (FILL_GAPS | RECALCULATE_ALL), as Task 3.4 registers it.</summary>
    private async Task RunModeAsync(string mode)
    {
        await using var conn = await Db.OpenConnectionAsync();
        await conn.ExecuteAsync("""
            INSERT INTO analytics.analysis_run (analysis_run_id, loop_id, purpose, state, manifest)
            VALUES (@run, '*', 'BACKFILL', 'FINISHED', jsonb_build_object('mode', @mode::text))
            """, new { run = _run, mode });
    }

    /// <summary>A boundary set stored the way CplmEvidenceConsumerService stores it: 3 series and the G15 decision record.</summary>
    private async Task<Guid[]> SeedAsync(string purpose, string caseState, Guid? run, int seed)
    {
        var store = new PostgresEvidenceBlobStore(Db);
        var endMs = new DateTimeOffset(_end).ToUnixTimeMilliseconds();
        var stored = new List<Guid>();
        for (var a = 0; a < 4; a++)
        {
            var all = a < 3 ? EvidenceArchiveSeed.ArtifactBytes(300 + 50 * a, 2, seed * 10 + a) : Array.Empty<byte>();
            var chunks = all.Chunk(4096).ToArray();
            var provenance = new Dictionary<string, object?>
            {
                ["loop_id"] = Loop, ["window_kind"] = "12h", ["purpose"] = purpose, ["window_end_ms"] = endMs,
                ["window_start_ms"] = endMs - 43_200_000L, ["emission_reason"] = "BOUNDARY", ["boundary_kind"] = "12h",
                ["plant_tz"] = "UTC", ["boundary_local_end"] = _end.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"), ["boundary_set_id"] = _set.ToString(),
            };
            if (run is { } r) provenance["analysis_run_id"] = r.ToString();
            if (a == 3) provenance["case_state"] = caseState;
            var id = Guid.NewGuid();
            var manifest = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["evidence_id"] = id.ToString(), ["method_run_id"] = Guid.NewGuid().ToString(), ["gate_id"] = a < 3 ? "G9" : "G15",
                ["artifact_kind"] = a < 3 ? "kind_" + a : "decision_record", ["role_or_path"] = a < 3 ? "PV" : "FUSION",
                ["data_type"] = "f64", ["columns"] = new[] { "x", "y" }, ["encoding"] = "f64le+gzip",
                ["chunk_count"] = chunks.Length, ["total_bytes"] = all.Length, ["sha256"] = EvidenceArchiveSeed.Sha(all),
                ["chunk_sha256"] = chunks.Select(EvidenceArchiveSeed.Sha).ToArray(), ["provenance"] = provenance,
            });
            var at = await store.UpsertManifestAsync(manifest, CancellationToken.None) ?? throw new InvalidOperationException("not stored");
            for (var c = 0; c < chunks.Length; c++)
            {
                var target = await store.ResolveChunkTargetAsync(id, c, EvidenceArchiveSeed.Sha(chunks[c]), CancellationToken.None) ?? at;
                await store.PutChunkAsync(target, c, EvidenceArchiveSeed.Sha(chunks[c]), chunks[c], CancellationToken.None);
            }
            await store.SetReadinessAsync(at, "COMPLETE", null, CancellationToken.None);
            stored.Add(at);
        }
        return stored.ToArray();
    }

    private async Task<(Guid[] Ids, int Missing, string? CaseState)?> ArchivedAsync()
    {
        await using var conn = await Db.OpenConnectionAsync();
        var rows = (await conn.QueryAsync<(Guid[] Ids, int Missing)>(
            "SELECT evidence_ids, missing_count FROM analytics.evidence_archive_run WHERE boundary_set_id = @s", new { s = _set })).ToList();
        if (rows.Count == 0) return null;
        var pack = await conn.ExecuteScalarAsync<byte[]>("SELECT payload FROM analytics.evidence_archive WHERE boundary_set_id = @s", new { s = _set });
        return (rows[0].Ids, rows[0].Missing, EvidenceArchiveBackfillRule.CaseStateOf(EvidenceArchivePack.Unpack(pack!).Select(a => a.Manifest)));
    }

    private static EvidenceArchiver Archiver(NpgsqlDataSource db, int waitPasses = 12) =>
        new(db, new EvidenceArchiveOptions { BackfillResultWaitPasses = waitPasses }, new EvidenceArchiveStats());

    private Task<ArchivePassResult> PassAsync(EvidenceArchiver? archiver = null) =>
        (archiver ?? Archiver(Db)).RunOnceAsync(DateTime.UtcNow.AddMinutes(20), CancellationToken.None);   // the BACKFILL set has settled

    [Fact]
    public async Task Complete_set_replaces_archived_incomplete_set()
    {
        await SeedAsync("LIVE", "INSUFFICIENT_DATA", null, 1);
        (await PassAsync()).SetsArchived.Should().Be(1);
        var recalculated = await SeedAsync("BACKFILL", "NO_CALL", _run, 2);
        await GateRowAsync(_run);

        (await PassAsync()).Backfill!.Replaced.Should().Be(1);
        var archived = (await ArchivedAsync())!.Value;
        archived.Ids.Should().BeEquivalentTo(recalculated);
        (archived.Missing, archived.CaseState).Should().Be((0, "NO_CALL"));
        (await PassAsync()).Backfill!.Replaced.Should().Be(0, "now complete: never replaced again");
    }

    [Fact]
    public async Task Complete_archived_set_is_never_replaced()
    {
        var live = await SeedAsync("LIVE", "CONFIRMED_OSCILLATION", null, 1);
        await PassAsync();
        await RunModeAsync("FILL_GAPS");
        await SeedAsync("BACKFILL", "NO_CALL", _run, 2);
        await GateRowAsync(_run);                                 // even with the row carrying the run: FILL_GAPS never replaces

        var pass = await PassAsync();
        (pass.Backfill!.Replaced, pass.Backfill.Added).Should().Be((0, 0));
        (await ArchivedAsync())!.Value.Ids.Should().BeEquivalentTo(live);
    }

    [Fact]
    public async Task Recalculate_all_replaces_a_complete_set_when_its_row_carries_the_run()
    {
        await SeedAsync("LIVE", "CONFIRMED_OSCILLATION", null, 1);
        await PassAsync();
        await RunModeAsync("RECALCULATE_ALL");
        var recalculated = await SeedAsync("BACKFILL", "NO_CALL", _run, 2);
        await GateRowAsync(null);                                 // not the official row yet: the set waits
        var archiver = Archiver(Db);

        (await PassAsync(archiver)).Backfill!.Waiting.Should().Be(1);
        await GateRowAsync(_run);
        (await PassAsync(archiver)).Backfill!.Replaced.Should().Be(1);
        var archived = (await ArchivedAsync())!.Value;
        archived.Ids.Should().BeEquivalentTo(recalculated);
        archived.CaseState.Should().Be("NO_CALL");
    }

    [Fact]
    public async Task Identical_set_is_not_packed_again_after_a_restart()
    {
        // final review B-I2 (deferred 3.5): a restart decides the lookback's sets again; the set already archived is the same
        // artifacts byte for byte, so it is left as it is (archived_at unchanged)
        await SeedAsync("LIVE", "CONFIRMED_OSCILLATION", null, 1);
        await PassAsync();
        await RunModeAsync("RECALCULATE_ALL");
        await SeedAsync("BACKFILL", "NO_CALL", _run, 2);
        await GateRowAsync(_run);
        (await PassAsync()).Backfill!.Replaced.Should().Be(1);
        await using var conn = await Db.OpenConnectionAsync();
        var at = await conn.ExecuteScalarAsync<DateTime>("SELECT archived_at FROM analytics.evidence_archive_run WHERE boundary_set_id = @s", new { s = _set });

        (await PassAsync(Archiver(Db))).Backfill!.Replaced.Should().Be(0, "a new archiver instance = a restart");

        (await conn.ExecuteScalarAsync<DateTime>("SELECT archived_at FROM analytics.evidence_archive_run WHERE boundary_set_id = @s", new { s = _set }))
            .Should().Be(at);
    }

    [Fact]
    public async Task Boundary_without_a_set_takes_only_a_complete_recalculated_set()
    {
        await SeedAsync("BACKFILL", "INSUFFICIENT_DATA", _run, 2);
        await GateRowAsync(_run, "INSUFFICIENT_DATA");
        (await PassAsync()).Backfill!.Added.Should().Be(0, "an incomplete set is never added where no set exists");
        (await ArchivedAsync()).Should().BeNull();

        var other = Guid.NewGuid();
        await using (var conn = await Db.OpenConnectionAsync()) await conn.ExecuteAsync("DELETE FROM analytics.evidence_manifest");
        var recalculated = await SeedAsync("BACKFILL", "NO_CALL", other, 3);
        await GateRowAsync(other);
        var pass = await PassAsync();
        (pass.SetsArchived, pass.Backfill!.Added).Should().Be((0, 1), "never through the live path");
        (await ArchivedAsync())!.Value.Ids.Should().BeEquivalentTo(recalculated);
    }

    [Fact]
    public async Task Skipped_gate_row_means_no_archive_change()
    {
        var live = await SeedAsync("LIVE", "INSUFFICIENT_DATA", null, 1);
        await PassAsync();
        await SeedAsync("BACKFILL", "NO_CALL", _run, 2);
        await GateRowAsync(null, "INSUFFICIENT_DATA");          // the recalculated result was kept out: the row is still live
        var archiver = Archiver(Db, waitPasses: 2);

        (await PassAsync(archiver)).Backfill!.Waiting.Should().Be(1);
        (await PassAsync(archiver)).Backfill!.Waiting.Should().Be(1);
        var dropped = await PassAsync(archiver);
        (dropped.Backfill!.Waiting, dropped.Backfill.Skipped, dropped.Backfill.Replaced).Should().Be((0, 1, 0));
        (await PassAsync(archiver)).Backfill!.Skipped.Should().Be(0, "decided: not read again");
        (await ArchivedAsync())!.Value.Ids.Should().BeEquivalentTo(live);
    }

    [Fact]
    public async Task Gate_row_arriving_later_archives_the_set_on_the_next_pass()
    {
        await SeedAsync("LIVE", "INSUFFICIENT_DATA", null, 1);
        await PassAsync();
        var recalculated = await SeedAsync("BACKFILL", "NO_CALL", _run, 2);
        await GateRowAsync(null, "INSUFFICIENT_DATA");
        var archiver = Archiver(Db);

        (await PassAsync(archiver)).Backfill!.Waiting.Should().Be(1, "the result consumer has not stored the row yet");
        await GateRowAsync(_run);
        (await PassAsync(archiver)).Backfill!.Replaced.Should().Be(1);
        (await ArchivedAsync())!.Value.Ids.Should().BeEquivalentTo(recalculated);
    }
}
