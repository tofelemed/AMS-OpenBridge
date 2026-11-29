using System.Globalization;
using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Traverse.IngestionService.Backfill.Gaps;
using Traverse.IngestionService.Models;
using Traverse.IngestionService.Pipeline;
using Traverse.IngestionService.Services;
using Xunit;

namespace Traverse.Tests.IngestionService.Gaps;

/// <summary>CHG-236 fix (task 1.2j): a cold start of the whole stack finds cplm-api not ready, so the registry has 0 loops
/// when the state store is restored. The restored loops wait (pending) and are seeded, with the STARTUP comparison, on the
/// first registry load that knows them -- and always before their first new sample is handled.</summary>
public class StartSeedTests
{
    private const long Minute = 60_000;
    private static readonly string[] Tags = { "FIC10301", "FIC10302", "FIC10303" };

    private sealed class FakeState(IReadOnlyList<LoopStateRow> rows) : ILoopStateStore
    {
        public Task<IReadOnlyList<LoopStateRow>> LoadAsync(Guid configId, CancellationToken ct) => Task.FromResult(rows);
        public Task SaveAsync(Guid configId, IEnumerable<LoopStateRow> r, CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>The registry: the first <paramref name="failures"/> calls time out, then it lists the given loops.</summary>
    private sealed class FlakyRegistry(int failures, string[] loops) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Interlocked.Increment(ref Calls) <= failures) throw new TaskCanceledException("HttpClient.Timeout of 15 seconds");
            var json = "{\"loops\":[" + string.Join(",", loops.Select(l =>
                $"{{\"loopId\":\"{l}\",\"site\":\"hdpe\",\"loopType\":\"FIC\",\"isActive\":true}}")) + "]}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }

    private sealed class NoSink : ILoopSampleSink
    {
        public bool Enabled => true;
        public Task PublishTupleAsync(LoopTuple tuple, CancellationToken ct) => Task.CompletedTask;
        public Task PublishDeadLetterAsync(string key, DeadLetterRecord record, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class Rig
    {
        public readonly long Now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        public readonly FakeGapStore Store = new();
        public readonly OtLoopSubscriber Subscriber;
        public readonly FlakyRegistry Handler;
        public readonly long Saved;
        private readonly bool _identical;

        /// <summary>When each loop was last emitted: apart by 25 minutes (per-loop rows), or all the same (one source-wide row).</summary>
        public long SavedOf(string tag) => _identical ? Saved : Now - (90 - 25 * Math.Max(0, Array.IndexOf(Tags, tag))) * Minute;

        public Rig(int failures, string[] stored, string[] registered, bool preloaded = false, bool identical = false)
        {
            _identical = identical;
            Saved = Now - 90 * Minute;
            Handler = new FlakyRegistry(failures, registered);
            var config = new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["Services:CplmApi"] = "http://registry.test" }).Build();
            var dead = NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Username=x;Password=x;Database=x;Timeout=1");
            var row = new DataSourceRow
            {
                ConfigId = GapRig.Source, Name = "seed-test", ProfileType = "MQTT_LOOP_SAMPLES",
                ConnectionUrl = "mqtt://127.0.0.1:1", Username = "x", ProfileConfig = "{}",
            };
            var settings = new LoopIngestConfig { ModeValueMap = new() { ["4"] = "AUT" } }.Resolve();
            var state = new FakeState(stored.Select(t => new LoopStateRow(t,
                new Dictionary<string, StoredMember> { ["pv"] = new(1, SavedOf(t), true) },
                new Dictionary<string, StoredMember>(), null, null, SavedOf(t), "FCS0101")).ToList());
            var cache = preloaded
                ? new LoopRegistryCache(registered.Select(t => new RegistryLoop(t, null, "hdpe", null, null, "FIC", true)).ToList())
                : new LoopRegistryCache();
            Subscriber = new OtLoopSubscriber(row, "", settings, new[] { "OT/#" }, 1,
                new CplmRegistryClient(new HttpClient(Handler), config), new NoSink(), new UnknownSourceInventory(),
                new UnknownSourceRepository(dead), new DataSourceRepository(dead),
                new SubscriberStatus { ConfigId = row.ConfigId, Name = row.Name }, NullLogger.Instance,
                cache, stateRepo: state,
                gaps: new GapDetectorFactory(Store, new GapOptions(), NullLoggerFactory.Instance, () => Now));
        }

        public Task Send(string tag, long ts) =>
            Subscriber.ProcessAsync($"OT/HDPE/FCS0101/Flow/{tag}/PIDParams/PV", Encoding.UTF8.GetBytes(
                $"{{\"value\":40,\"quality\":\"GOOD\",\"ts\":{ts.ToString(CultureInfo.InvariantCulture)}}}"), false, default);

        public async Task<IReadOnlyList<DataGap>> Rows()
        {
            Subscriber.Gaps!.Sweep(Now);
            await Subscriber.Gaps.FlushAsync();
            return Store.Rows.ToList();
        }
    }

    [Fact]
    public async Task Registry_loads_on_the_second_attempt_and_every_restored_loop_gets_its_startup_gap()
    {
        var rig = new Rig(failures: 1, Tags, Tags);
        await rig.Subscriber.RefreshRegistryAsync(default);          // attempt 1: times out, 0 loops
        await rig.Subscriber.SeedFromStateStoreAsync(default);
        rig.Subscriber.PendingSeedCount.Should().Be(3, "the registry is not loaded: the restored loops wait");
        await rig.Subscriber.RefreshRegistryAsync(default);          // attempt 2: loads
        rig.Subscriber.PendingSeedCount.Should().Be(0);

        var first = rig.Now - 1000;
        foreach (var t in Tags) await rig.Send(t, first);
        var rows = await rig.Rows();

        rows.Should().HaveCount(3).And.OnlyContain(g => g.Origin == GapOrigins.Startup && g.EndMs == first);
        rows.Select(g => (g.LoopId, g.StartMs)).Should().BeEquivalentTo(Tags.Select(t => ((string?)t, rig.SavedOf(t))));
    }

    [Fact]
    public async Task Loops_saved_together_give_the_one_source_wide_gap_a_normal_start_gives()
    {
        var rig = new Rig(failures: 1, Tags, Tags, identical: true);
        await rig.Subscriber.RefreshRegistryAsync(default);
        await rig.Subscriber.SeedFromStateStoreAsync(default);
        await rig.Subscriber.RefreshRegistryAsync(default);
        var first = rig.Now - 1000;
        foreach (var t in Tags) await rig.Send(t, first);

        (await rig.Rows()).Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            LoopId = (string?)null, StartMs = rig.Saved, EndMs = (long?)first, State = GapStates.Closed, Origin = GapOrigins.Startup,
        });
    }

    [Fact]
    public async Task A_sample_that_arrives_before_the_registry_loads_does_not_lose_the_stored_value_or_its_gap()
    {
        var rig = new Rig(failures: 1, Tags, Tags);
        await rig.Subscriber.RefreshRegistryAsync(default);
        await rig.Subscriber.SeedFromStateStoreAsync(default);
        await rig.Send(Tags[0], rig.Now - 2000);                      // parked: the registry cannot resolve it yet
        rig.Subscriber.Joiner.StateSnapshot().Should().BeEmpty("nothing of the loop overwrote the stored state");
        rig.Subscriber.PendingSeedCount.Should().Be(3);

        await rig.Subscriber.RefreshRegistryAsync(default);
        await rig.Send(Tags[0], rig.Now - 1000);
        var gap = (await rig.Rows()).Should().ContainSingle().Subject;
        gap.Should().BeEquivalentTo(new { LoopId = (string?)Tags[0], StartMs = rig.SavedOf(Tags[0]), EndMs = (long?)(rig.Now - 1000) });
    }

    [Fact]
    public async Task A_preloaded_registry_seeds_at_once_and_the_first_sample_closes_the_gap()
    {
        var rig = new Rig(failures: 0, Tags, Tags, preloaded: true);
        await rig.Subscriber.SeedFromStateStoreAsync(default);
        await rig.Subscriber.RunStartupAsync(default);
        rig.Subscriber.PendingSeedCount.Should().Be(0);
        await rig.Send(Tags[1], rig.Now - 1000);
        (await rig.Rows()).Should().ContainSingle().Which.StartMs.Should().Be(rig.SavedOf(Tags[1]));
    }

    [Fact]
    public async Task A_retired_loop_is_not_seeded_and_has_no_gap()
    {
        var rig = new Rig(failures: 1, Tags.Append("FIC99999").ToArray(), Tags);
        await rig.Subscriber.RefreshRegistryAsync(default);
        await rig.Subscriber.SeedFromStateStoreAsync(default);
        await rig.Subscriber.RefreshRegistryAsync(default);

        rig.Subscriber.PendingSeedCount.Should().Be(0, "the unknown loop is dropped after the first successful load");
        rig.Subscriber.Joiner.StateSnapshot().Select(s => s.LoopId).Should().BeEquivalentTo(Tags);
        await rig.Send("FIC99999", rig.Now - 1000);
        (await rig.Rows()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_normal_start_is_unchanged()
    {
        var rig = new Rig(failures: 0, Tags, Tags);
        await rig.Subscriber.RefreshRegistryAsync(default, runStartup: false);
        await rig.Subscriber.SeedFromStateStoreAsync(default);
        await rig.Subscriber.RunStartupAsync(default);
        rig.Subscriber.PendingSeedCount.Should().Be(0);
        rig.Subscriber.Joiner.StateSnapshot().Should().HaveCount(3);
        await rig.Send(Tags[2], rig.Now - 1000);
        var gap = (await rig.Rows()).Should().ContainSingle().Subject;
        gap.Should().BeEquivalentTo(new { LoopId = (string?)Tags[2], StartMs = rig.SavedOf(Tags[2]), Origin = GapOrigins.Startup });
        rig.Handler.Calls.Should().Be(1);
    }

    private static DataGap OpenRow(string? loop, long start) => new()
    {
        GapId = Guid.NewGuid(), DataSourceId = GapRig.Source, LoopId = loop, StartMs = start,
        State = GapStates.Open, Origin = GapOrigins.Live, CreatedAt = DateTime.UtcNow,
    };

    [Fact]
    public async Task A_source_wide_row_open_at_shutdown_is_adopted_with_its_members_and_closes_on_recovery()
    {
        var rig = new Rig(failures: 1, Tags, Tags, identical: true);
        rig.Store.Rows.Add(OpenRow(null, rig.Saved));
        await rig.Subscriber.RefreshRegistryAsync(default);
        await rig.Subscriber.SeedFromStateStoreAsync(default);
        await rig.Subscriber.RefreshRegistryAsync(default);          // the registry loads: seed, then take over, then check
        var first = rig.Now - 1000;
        foreach (var t in Tags) await rig.Send(t, first);

        (await rig.Rows()).Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            LoopId = (string?)null, StartMs = rig.Saved, EndMs = (long?)first, State = GapStates.Closed,
        }, "the open row is closed by the recovery, not left open and not joined by a second row");
    }

    [Fact]
    public async Task A_per_loop_row_open_at_shutdown_is_adopted_and_no_second_startup_row_is_made()
    {
        var rig = new Rig(failures: 1, Tags, Tags);
        rig.Store.Rows.Add(OpenRow(Tags[0], rig.SavedOf(Tags[0])));
        await rig.Subscriber.RefreshRegistryAsync(default);
        await rig.Subscriber.SeedFromStateStoreAsync(default);
        await rig.Subscriber.RefreshRegistryAsync(default);
        await rig.Send(Tags[0], rig.Now - 1000);

        var rows = await rig.Rows();
        rows.Where(r => r.LoopId == Tags[0]).Should().ContainSingle().Which.EndMs.Should().Be(rig.Now - 1000);
    }

    [Fact]
    public async Task A_first_sample_while_the_startup_step_runs_waits_for_it_and_its_gap_is_recorded_once()
    {
        var rig = new Rig(failures: 1, Tags, Tags);
        await rig.Subscriber.RefreshRegistryAsync(default);
        await rig.Subscriber.SeedFromStateStoreAsync(default);
        var refresh = rig.Subscriber.RefreshRegistryAsync(default);   // loads and runs the step
        var sample = rig.Send(Tags[0], rig.Now - 1000);               // races it: resolves, then waits for the step
        await Task.WhenAll(refresh, sample);
        await rig.Send(Tags[0], rig.Now - 500);

        (await rig.Rows()).Where(r => r.LoopId == Tags[0]).Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new { StartMs = rig.SavedOf(Tags[0]), EndMs = (long?)(rig.Now - 1000) });
    }

    [Fact]
    public async Task A_registry_pass_that_throws_is_followed_by_one_that_still_runs_the_startup_step()
    {
        var rig = new Rig(failures: 0, Tags, Tags);
        rig.Subscriber.OnRegistryPull = n => n == 1 ? throw new InvalidOperationException("boom") : Task.CompletedTask;
        await rig.Subscriber.SeedFromStateStoreAsync(default);
        await rig.Subscriber.RegistryTickAsync(default);              // throws inside: logged, not escaped
        rig.Subscriber.PendingSeedCount.Should().Be(3);
        await rig.Subscriber.RegistryTickAsync(default);              // the next pass loads and runs the step
        rig.Subscriber.PendingSeedCount.Should().Be(0);
        await rig.Send(Tags[0], rig.Now - 1000);
        (await rig.Rows()).Should().ContainSingle().Which.StartMs.Should().Be(rig.SavedOf(Tags[0]));
    }

    [Fact]
    public async Task A_shutdown_still_ends_the_registry_pass()
    {
        var rig = new Rig(failures: 0, Tags, Tags);
        using var cts = new CancellationTokenSource();
        rig.Subscriber.OnRegistryPull = _ => { cts.Cancel(); cts.Token.ThrowIfCancellationRequested(); return Task.CompletedTask; };
        await FluentActions.Awaiting(() => rig.Subscriber.RegistryTickAsync(cts.Token)).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void The_retry_interval_is_the_shorter_of_15_seconds_and_the_refresh_interval()
    {
        OtLoopSubscriber.RegistryInterval(loaded: false, refreshSeconds: 60).Should().Be(TimeSpan.FromSeconds(15));
        OtLoopSubscriber.RegistryInterval(loaded: false, refreshSeconds: 5).Should().Be(TimeSpan.FromSeconds(5));
        OtLoopSubscriber.RegistryInterval(loaded: true, refreshSeconds: 60).Should().Be(TimeSpan.FromSeconds(60));
    }
}
