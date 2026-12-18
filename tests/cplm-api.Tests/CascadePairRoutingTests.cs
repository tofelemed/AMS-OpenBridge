// Loop types Phase 3 (CHG-293): the live response topic carries a second record kind, CASCADE_PAIR_RESPONSE. The store routes
// it to the pair store BEFORE its event_id / method_run_id checks (it has neither); a G12 result - with or without its new
// "cascade" object - takes exactly the old path. Pair records are live-only: one on the backfill topic is dropped and counted.
// Nothing listens on port 1: a record that reaches the database throws NpgsqlException, so "no throw" proves it never did.
using System.Text.Json.Nodes;
using FluentAssertions;
using Npgsql;
using Traverse.CplmApi.BackgroundServices;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Backfill;
using Traverse.CplmApi.Services.Structures;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class CascadePairRoutingTests
{
    private const string LiveTopic = "traverse.cpa.clpm.response.results.v1";
    private const string BackfillTopic = "traverse.cpa.clpm.response.results.backfill.v1";

    private static NpgsqlDataSource Unreachable() =>
        NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Database=none;Username=none;Timeout=1");

    /// <summary>A store whose pair path is recorded instead of written.</summary>
    private static (ResponseResultStore Store, List<CascadePairRecord> Pairs) Seamed(NpgsqlDataSource db)
    {
        var pairs = new List<CascadePairRecord>();
        return (new ResponseResultStore(db, null, (r, _) => { pairs.Add(r); return Task.FromResult(true); }), pairs);
    }

    private static string G12WithCascade()
    {
        var node = JsonNode.Parse(Backfill.BackfillResponseJson.Make(Guid.NewGuid(), Guid.NewGuid(), 1_789_600_000_000, 1_789_600_900_000,
            "COMPLETE", "", "LIVE", ""))!.AsObject();
        node["cascade"] = JsonNode.Parse("""{"role":"SLAVE","partner_loop_id":"TIC10403","own_mode":"CAS","partner_mode":"AUT","cascade_state":"CLOSED"}""");
        return node.ToJsonString();
    }

    [Fact]
    public async Task A_pair_record_goes_to_the_pair_store_not_the_G12_path()
    {
        await using var db = Unreachable();
        var (store, pairs) = Seamed(db);
        (await store.ApplyAsync(CascadePairRecordTests.Record(), CancellationToken.None)).Should().BeTrue("stored");
        pairs.Should().ContainSingle().Which.StructureId.Should().Be(CascadePairRecordTests.Structure);
    }

    [Fact]
    public async Task A_malformed_pair_record_is_unparseable_and_stores_nothing()
    {
        await using var db = Unreachable();
        var (store, pairs) = Seamed(db);
        (await store.ApplyAsync(CascadePairRecordTests.Record(pairId: ""), CancellationToken.None)).Should().BeFalse();
        (await store.ApplyAsync(CascadePairRecordTests.Record(structureId: "nope"), CancellationToken.None)).Should().BeFalse();
        pairs.Should().BeEmpty();
    }

    [Fact]
    public async Task A_G12_result_with_its_cascade_object_still_takes_the_old_path()
    {
        await using var db = Unreachable();
        var (store, pairs) = Seamed(db);
        var act = () => store.ApplyAsync(G12WithCascade(), CancellationToken.None);
        await act.Should().ThrowAsync<NpgsqlException>("the G12 result goes to the response tables, unchanged");
        pairs.Should().BeEmpty();
    }

    [Fact]
    public async Task A_G12_result_without_ids_is_still_unparseable()
    {
        await using var db = Unreachable();
        var (store, pairs) = Seamed(db);
        (await store.ApplyAsync("""{"loop_id":"X","cascade":{"role":"MASTER"}}""", CancellationToken.None)).Should().BeFalse();
        pairs.Should().BeEmpty();
    }

    [Fact]
    public async Task The_DI_constructor_wires_the_real_pair_store()
    {
        await using var db = Unreachable();
        var act = () => new ResponseResultStore(db).ApplyAsync(CascadePairRecordTests.Record(), CancellationToken.None);
        await act.Should().ThrowAsync<NpgsqlException>("the default pair store writes to the database");
    }

    [Fact]
    public async Task A_pair_record_on_the_live_topic_is_stored()
    {
        await using var db = Unreachable();
        var (store, pairs) = Seamed(db);
        var guard = new BackfillTopicGuard("response", LiveTopic, BackfillTopic, new Backfill.ListLog());
        (await CplmResponseConsumerService.ApplyAsync(store, guard, LiveTopic, CascadePairRecordTests.Record(), CancellationToken.None)).Should().BeTrue();
        pairs.Should().ContainSingle();
        guard.LiveOnBackfillDropped.Should().Be(0);
        guard.BackfillOnLiveDropped.Should().Be(0);
    }

    [Theory]
    [InlineData("LIVE")]
    [InlineData("BACKFILL")]
    public async Task A_pair_record_on_the_backfill_topic_is_dropped_and_counted(string purpose)
    {
        await using var db = Unreachable();
        var (store, pairs) = Seamed(db);
        var guard = new BackfillTopicGuard("response", LiveTopic, BackfillTopic, new Backfill.ListLog());
        (await CplmResponseConsumerService.ApplyAsync(store, guard, BackfillTopic, CascadePairRecordTests.Record(purpose: purpose), CancellationToken.None))
            .Should().BeTrue("handled (dropped), its offset goes on");
        pairs.Should().BeEmpty();
        guard.LiveOnBackfillDropped.Should().Be(1);
    }

    [Fact]
    public async Task A_recalculated_G12_result_on_the_backfill_topic_still_goes_to_the_backfill_writer()
    {
        await using var db = Unreachable();
        var (store, pairs) = Seamed(db);
        var guard = new BackfillTopicGuard("response", LiveTopic, BackfillTopic, new Backfill.ListLog());
        // no run id: the backfill writer skips it before any connection (CHG-235, unchanged)
        var json = Backfill.BackfillResponseJson.Make(Guid.NewGuid(), Guid.NewGuid(), 1_789_600_000_000, 1_789_600_900_000, "COMPLETE", "", "BACKFILL", "");
        (await CplmResponseConsumerService.ApplyAsync(store, guard, BackfillTopic, json, CancellationToken.None)).Should().BeTrue();
        guard.LiveOnBackfillDropped.Should().Be(0);
        pairs.Should().BeEmpty();
    }
}
