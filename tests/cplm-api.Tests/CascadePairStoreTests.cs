// Loop types Phase 3 (CHG-293 / CHG-294): the cascade pair store against the REAL traverse_cplm database (lab Postgres, TestDb),
// like the other structure integration tests. Probe structures are created and deleted by the test, with their pair records.
// The envelope re-publish is recorded by ControlStructureStoreTests' stub. PENDING THE LAB: not run when this was written.
using System.Reflection;
using Dapper;
using FluentAssertions;
using Npgsql;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Structures;
using Xunit;

namespace Traverse.CplmApi.Tests;

[Trait("Category", "Integration")]
[Collection("instrument-bindings-lab")]   // writes the shared lab database: serialised with the other lab tests
public sealed class CascadePairStoreTests : IAsyncLifetime
{
    private NpgsqlDataSource _db = null!;
    private CascadePairStore _store = null!;
    private ControlStructureStoreTests.PublishRecorder _published = null!;
    private readonly Guid _structure = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        _db = NpgsqlDataSource.Create(TestDb.ConnectionString());
        var proxy = DispatchProxy.Create<ICpmLoopRegistryService, ControlStructureStoreTests.PublishRecorder>();
        _published = (ControlStructureStoreTests.PublishRecorder)(object)proxy;
        _store = new CascadePairStore(_db, proxy);
        await CascadePairSchema.EnsureAsync(_db, default);
        await using var conn = await _db.OpenConnectionAsync();
        await conn.ExecuteAsync("""
            INSERT INTO cpm.control_structure (structure_id, kind, name, status, valid_from, created_by)
            VALUES (@id, 'CASCADE', 'pair probe', 'PROPOSED', NOW(), 'test')
            """, new { id = _structure });
    }

    public async Task DisposeAsync()
    {
        await using var conn = await _db.OpenConnectionAsync();
        await conn.ExecuteAsync("DELETE FROM analytics.cascade_response_pair WHERE structure_id = @id", new { id = _structure });
        await conn.ExecuteAsync("DELETE FROM cpm.control_structure WHERE structure_id = @id", new { id = _structure });
        await _db.DisposeAsync();
    }

    private static CascadePairRecord Rec(Guid structure, Guid pair, double? ratio, string state, string? reason, long at) =>
        new(pair, structure, "TIC10403", "FIC10402", ratio, state, reason, "MODEL", null, Guid.NewGuid(), Guid.NewGuid(),
            "VALIDATED", "VALIDATED", at, "LIVE",
            $$"""{"record_kind":"CASCADE_PAIR_RESPONSE","pair_record_id":"{{pair}}","structure_id":"{{structure}}","speed_ratio":{{(ratio?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null")}},"computed_at_ms":{{at}}}""");

    [Fact]
    public async Task A_redelivery_updates_the_same_row_and_only_a_moved_ratio_republishes()
    {
        var pair = Guid.NewGuid();
        (await _store.ApplyAsync(Rec(_structure, pair, 5.2, "GOOD", null, 1_000), default)).Should().BeTrue();
        _published.Published.Should().ContainSingle().Which.Should().Equal("TIC10403", "FIC10402");

        (await _store.ApplyAsync(Rec(_structure, pair, 5.24, "GOOD", null, 1_000), default)).Should().BeTrue();
        _published.Published.Should().HaveCount(1, "5.24 is still 5.2: no republish");

        (await _store.ApplyAsync(Rec(_structure, Guid.NewGuid(), 2.5, "POOR", null, 2_000), default)).Should().BeTrue();
        _published.Published.Should().HaveCount(2, "the newest moved to POOR");

        await using var conn = await _db.OpenConnectionAsync();
        (await conn.ExecuteScalarAsync<long>("SELECT count(*) FROM analytics.cascade_response_pair WHERE structure_id = @id", new { id = _structure }))
            .Should().Be(2);
        (await conn.ExecuteScalarAsync<double>("SELECT speed_ratio FROM analytics.cascade_response_pair WHERE pair_record_id = @pair", new { pair }))
            .Should().Be(5.24);
    }

    [Fact]
    public async Task An_older_record_arriving_late_does_not_move_the_newest()
    {
        await _store.ApplyAsync(Rec(_structure, Guid.NewGuid(), 5.2, "GOOD", null, 2_000), default);
        await _store.ApplyAsync(Rec(_structure, Guid.NewGuid(), null, "NOT_RESOLVABLE", "INNER_MODEL_MISSING", 1_000), default);
        _published.Published.Should().HaveCount(1);

        await using var conn = await _db.OpenConnectionAsync();
        var latest = await CascadePairStore.ReadLatestAsync(conn, new[] { _structure, Guid.NewGuid() });
        latest.Should().ContainSingle();
        latest[_structure].State.Should().Be("GOOD");
        latest[_structure].Value.Should().Be(5.2);
        latest[_structure].AtMs.Should().Be(2_000);
    }

    [Fact]
    public async Task History_is_null_for_an_unknown_structure_and_empty_for_one_without_records()
    {
        (await _store.HistoryAsync(Guid.NewGuid(), 20, default)).Should().BeNull();
        (await _store.HistoryAsync(_structure, 20, default)).Should().BeEmpty();
        await _store.ApplyAsync(Rec(_structure, Guid.NewGuid(), 5.2, "GOOD", null, 1_000), default);
        await _store.ApplyAsync(Rec(_structure, Guid.NewGuid(), 6.0, "GOOD", null, 3_000), default);
        var h = await _store.HistoryAsync(_structure, 1, default);
        h.Should().ContainSingle().Which.Should().Contain("3000");
    }

    [Fact]
    public async Task The_purge_keeps_the_newest_record_of_each_structure()
    {
        await _store.ApplyAsync(Rec(_structure, Guid.NewGuid(), 5.2, "GOOD", null, 1_000), default);
        var newest = Guid.NewGuid();
        await _store.ApplyAsync(Rec(_structure, newest, 6.0, "GOOD", null, 2_000), default);
        await using (var conn = await _db.OpenConnectionAsync())
            await conn.ExecuteAsync("UPDATE analytics.cascade_response_pair SET created_at = NOW() - interval '200 days' WHERE structure_id = @id",
                new { id = _structure });

        (await CascadePairStore.PurgeAsync(_db, 90, 5_000, default)).Should().BeGreaterThanOrEqualTo(1);

        await using var c = await _db.OpenConnectionAsync();
        (await c.QueryAsync<Guid>("SELECT pair_record_id FROM analytics.cascade_response_pair WHERE structure_id = @id", new { id = _structure }))
            .Should().Equal(newest);
    }
}
