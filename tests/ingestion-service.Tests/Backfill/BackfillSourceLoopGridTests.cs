using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Traverse.IngestionService.Backfill;
using Traverse.IngestionService.Backfill.Gaps;
using Traverse.IngestionService.Models;
using Traverse.IngestionService.Pipeline;
using Traverse.IngestionService.Services;
using Xunit;

namespace Traverse.Tests.IngestionService.Backfill;

/// <summary>CHG-228 Task 1.2e (P1): a loop is replayed on the grid of the live MQTT source that feeds it (that source's
/// ingestion.loop_state rows), not on one grid for the whole history source. Fallbacks, in order, for a loop no live
/// source feeds: the history source's own loop_ingest, the oldest active live source, the defaults.</summary>
public class BackfillSourceLoopGridTests
{
    private static readonly DateTime Day = new(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);

    private static DataSourceRow Live(string name, int grid, int ageMinutes, string broker = "", string topic = "",
        Action<LoopIngestConfig>? tweak = null)
    {
        var loopIngest = new LoopIngestConfig { GridSeconds = grid };
        tweak?.Invoke(loopIngest);
        var cfg = new ProfileConfig
        {
            LoopIngest = loopIngest,
            Mqtt = new MqttConfig { Topics = new List<string> { topic.Length > 0 ? topic : $"OT/{name}/#" } },
        };
        return new DataSourceRow
        {
            ConfigId = Guid.NewGuid(), Name = name, ProfileType = LoopSourceConflicts.LoopProfile, IsActive = true,
            ConnectionUrl = broker.Length > 0 ? broker : $"mqtt://{name.ToLowerInvariant()}:1883",
            CreatedAt = Day.AddMinutes(-ageMinutes), ProfileConfig = cfg.ToJson(),
        };
    }

    /// <summary>ingestion.loop_state: the loops each live source holds, and their last_emitted_ts_ms (0 unless set).</summary>
    private sealed class LoopState : ILoopFeedState
    {
        public readonly Dictionary<Guid, string[]> Rows = new();
        public readonly Dictionary<(Guid, string), long> LastEmitted = new();
        public Task<IReadOnlyDictionary<string, long>> LastEmittedAsync(Guid liveSourceId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<string, long>>((Rows.TryGetValue(liveSourceId, out var ids) ? ids : Array.Empty<string>())
                .ToDictionary(id => id, id => LastEmitted.GetValueOrDefault((liveSourceId, id)), StringComparer.OrdinalIgnoreCase));
    }

    private readonly LoopState _state = new();

    private Task<LoopSettingsPlan> Plan(ProfileConfig history, params DataSourceRow[] active) =>
        BackfillLoopSettings.ResolveAsync(history, active, _state, default);

    [Fact]
    public async Task Each_loop_replays_on_the_grid_of_the_live_source_that_feeds_it()
    {
        var five = Live("Gateway A", 5, ageMinutes: 60);
        var ten = Live("Gateway B", 10, ageMinutes: 30);
        _state.Rows[five.ConfigId] = new[] { "FIC101" };
        _state.Rows[ten.ConfigId] = new[] { "FIC201" };

        var plan = await Plan(new ProfileConfig(), five, ten);

        plan.For("FIC101").Settings.GridSeconds.Should().Be(5);
        plan.For("fic201").Settings.GridSeconds.Should().Be(10, "loop ids match case-insensitively, as the registry does");
        plan.For("FIC101").Origin.Should().Be("live source 'Gateway A'");
        plan.For("FIC201").Origin.Should().Be("live source 'Gateway B'");
    }

    [Fact]
    public async Task A_loop_no_live_source_feeds_takes_the_history_sources_own_settings_first()
    {
        var ten = Live("Gateway B", 10, ageMinutes: 30);
        _state.Rows[ten.ConfigId] = new[] { "FIC201" };
        var own = new ProfileConfig { LoopIngest = new LoopIngestConfig { GridSeconds = 2 } };

        var choice = (await Plan(own, ten)).For("FIC999");

        choice.Settings.GridSeconds.Should().Be(2);
        choice.Origin.Should().Be("no live source feeds this loop: the history source's own settings");
    }

    [Fact]
    public async Task A_loop_no_live_source_feeds_then_takes_the_oldest_live_source()
    {
        var older = Live("Gateway B", 10, ageMinutes: 90);
        var newer = Live("Gateway A", 5, ageMinutes: 30);
        _state.Rows[newer.ConfigId] = new[] { "FIC101" };

        var choice = (await Plan(new ProfileConfig(), newer, older)).For("FIC999");

        choice.Settings.GridSeconds.Should().Be(10);
        choice.Origin.Should().Be("no live source feeds this loop: the oldest live source 'Gateway B'");
    }

    [Fact]
    public async Task A_loop_no_live_source_feeds_then_takes_the_defaults()
    {
        var choice = (await Plan(new ProfileConfig())).For("FIC999");

        choice.Settings.GridSeconds.Should().Be(5);
        choice.Origin.Should().Be("no live source feeds this loop: the defaults");
    }

    [Fact]
    public async Task The_history_sources_own_settings_keep_how_OT_is_read_and_take_the_live_grid()
    {
        var ten = Live("Gateway B", 10, ageMinutes: 30);
        _state.Rows[ten.ConfigId] = new[] { "FIC201" };
        var own = new ProfileConfig
        {
            LoopIngest = new LoopIngestConfig
            {
                GridSeconds = 2, ParamRoles = new() { ["PV_VAL"] = "pv" }, ModeValueMap = new() { ["4"] = "AUT" },
            },
        };

        var choice = (await Plan(own, ten)).For("FIC201");

        choice.Settings.GridSeconds.Should().Be(10, "live joins this loop on its source's grid");
        choice.Settings.ParamRoles.Should().Contain("PV_VAL", "pv");
        choice.Settings.ModeValueMap.Should().Contain("4", "AUT");
        choice.Origin.Should().Be("live source 'Gateway B'");
    }

    [Fact]
    public async Task A_loop_two_live_sources_hold_follows_the_one_that_emitted_it_last()
    {
        // Fix round 1 (M1): the loop moved from A to B; A's row stays, but its last_emitted_ts_ms stopped advancing.
        var older = Live("Gateway A", 5, ageMinutes: 90);
        var newer = Live("Gateway B", 10, ageMinutes: 30);
        _state.Rows[older.ConfigId] = new[] { "FIC101" };
        _state.Rows[newer.ConfigId] = new[] { "FIC101" };
        _state.LastEmitted[(older.ConfigId, "FIC101")] = 1_000;
        _state.LastEmitted[(newer.ConfigId, "FIC101")] = 5_000;

        var choice = (await Plan(new ProfileConfig(), older, newer)).For("FIC101");

        choice.Settings.GridSeconds.Should().Be(10);
        choice.Origin.Should().Be("live source 'Gateway B' (newest data of 2 live sources holding this loop)");
    }

    [Fact]
    public async Task Two_live_sources_with_the_same_last_emitted_time_resolve_to_the_oldest()
    {
        var older = Live("Gateway A", 5, ageMinutes: 90);
        var newer = Live("Gateway B", 10, ageMinutes: 30);
        _state.Rows[older.ConfigId] = new[] { "FIC101" };
        _state.Rows[newer.ConfigId] = new[] { "FIC101" };

        var choice = (await Plan(new ProfileConfig(), newer, older)).For("FIC101");

        choice.Settings.GridSeconds.Should().Be(5);
        choice.Origin.Should().Be("live source 'Gateway A' (newest data of 2 live sources holding this loop)");
    }

    [Fact]
    public async Task A_live_source_with_other_names_and_MODE_codes_changes_only_the_grid_and_the_loop_still_publishes()
    {
        // Fix round 1 (I1): only the grid comes from the feeding source; names, MODE codes and quality protocol stay the
        // fallback's (here the oldest live source's), as before Task 1.2e. The OT history uses the fallback's names.
        var oldest = Live("Gateway A", 5, ageMinutes: 90, tweak: li => li.ModeValueMap = new() { ["4"] = "AUT" });
        var other = Live("Gateway B", 10, ageMinutes: 30, tweak: li =>
        {
            li.ParamRoles = new() { ["PV"] = null, ["PV_X"] = "pv" };
            li.ModeValueMap = new() { ["4"] = "MAN" };
            li.QualityProtocol = "OPC_UA";
        });
        _state.Rows[other.ConfigId] = new[] { "FIC201" };
        var plan = await Plan(new ProfileConfig(), oldest, other);

        var settings = plan.For("FIC201").Settings;
        settings.Should().BeEquivalentTo(plan.Fallback with { GridSeconds = 10 });
        settings.ParamRoles.Should().Contain("PV", "pv").And.NotContainKey("PV_X");
        settings.QualityProtocol.Should().Be(QualityProtocol.STRING_ENUM);

        var sources = new FakeSources { Loops = plan };
        sources.History.Points["FIC201"] = Bf.Series(Bf.FromMs - Bf.Hour, Bf.FromMs + 2 * Bf.Hour);
        var registry = new FakeRegistry();
        registry.Loops.Add(Bf.Loop("FIC201"));
        var store = new FakeRunStore();
        var publisher = new FakePublisher();
        await store.TryStartAsync(new NewBackfillRun(Bf.SourceId, new[] { "FIC201" }, Bf.FromMs, Bf.FromMs + Bf.Hour,
            BackfillTriggers.Manual, "tester"), default);
        var ours = new FakeHistorian();
        await new BackfillRunner(store, sources, registry, ours, new BackfillPreviewer(ours), () => publisher,
            new FakeRollup(), new FakeRunClock(), Bf.Options, NullLogger<BackfillRunner>.Instance).RunOnceAsync(default);

        publisher.Delivered.Should().HaveCount(360).And.OnlyContain(t => t.GridSeconds == 10 && t.Mode == "AUT");
    }

    [Fact]
    public async Task A_parked_duplicate_feed_and_an_inactive_source_are_not_live_sources()
    {
        var winner = Live("Gateway A", 5, ageMinutes: 90, broker: "mqtt://broker:1883", topic: "OT/#");
        var duplicate = Live("Gateway A copy", 10, ageMinutes: 30, broker: "mqtt://broker:1883", topic: "OT/#");
        var off = Live("Gateway C", 20, ageMinutes: 10);
        off.IsActive = false;
        _state.Rows[duplicate.ConfigId] = new[] { "FIC301" };
        _state.Rows[off.ConfigId] = new[] { "FIC401" };

        var plan = await Plan(new ProfileConfig(), winner, duplicate, off);

        plan.For("FIC301").Settings.GridSeconds.Should().Be(5, "the duplicate feed is never started (CHG-062)");
        plan.For("FIC301").Origin.Should().StartWith(BackfillLoopSettings.NoLiveSource);
        plan.For("FIC401").Origin.Should().StartWith(BackfillLoopSettings.NoLiveSource);
    }

    [Fact]
    public void The_old_entry_point_still_gives_the_fallback()
    {
        var live = Live("Gateway A", 2, ageMinutes: 30);
        BackfillSourceFactory.SettingsFor(new ProfileConfig(), new[] { live }).GridSeconds.Should().Be(2);
    }

    [Fact]
    public async Task The_run_log_groups_loops_by_grid_and_origin()
    {
        var five = Live("Gateway A", 5, ageMinutes: 60);
        var ten = Live("Gateway B", 10, ageMinutes: 30);
        _state.Rows[five.ConfigId] = new[] { "FIC101", "FIC102" };
        _state.Rows[ten.ConfigId] = new[] { "FIC201" };
        var source = new BackfillSource(Bf.SourceId, new FakeHistory(), new OtIotDbLayout(Bf.Template),
            new LoopIngestConfig().Resolve()) { Loops = await Plan(new ProfileConfig(), five, ten) };

        var groups = BackfillLoopSettings.Groups(source, new[] { "FIC101", "FIC201", "FIC102", "FIC999" }.Select(id => Bf.Loop(id)));

        groups.Should().BeEquivalentTo(new[]
        {
            new LoopGridGroup(5, "live source 'Gateway A'", new[] { "FIC101", "FIC102" }),
            new LoopGridGroup(10, "live source 'Gateway B'", new[] { "FIC201" }),
            new LoopGridGroup(5, "no live source feeds this loop: the oldest live source 'Gateway A'", new[] { "FIC999" }),
        }, o => o.WithStrictOrdering());
        groups[2].Fallback.Should().BeTrue();
        groups[0].Fallback.Should().BeFalse();
    }

    [Fact]
    public void A_source_without_a_quality_series_assumes_GOOD_for_every_loops_settings()
    {
        var h = new IotDbHistoryConfig
        {
            RestUrl = "http://ot-iotdb:18080", PathTemplate = "root.traverse.ua.cpa.**.{loop}", ValueMeasurement = "",
            QualityMeasurement = "",
        };
        var client = new IotDbRestQueryClient(new HttpClient(new Empty()), new IotDbEndpoint("http://ot-iotdb:18080", "r", "x"));
        var opcUa = new LoopIngestConfig { QualityProtocol = "OPC_UA", GridSeconds = 10 }.Resolve();
        var plan = new LoopSettingsPlan(opcUa, "fallback",
            new Dictionary<string, LoopReplaySettings> { ["FIC201"] = new(opcUa, "live source 'Gateway B'") });

        var source = BackfillSourceFactory.Assemble(Bf.SourceId, h, client, plan, new OtDeviceDirectory(), "s");

        source.SettingsOf("FIC201").QualityProtocol.Should().Be(QualityProtocol.STRING_ENUM);
        source.SettingsOf("FIC201").GridSeconds.Should().Be(10);
        source.SettingsOf("FIC999").QualityProtocol.Should().Be(QualityProtocol.STRING_ENUM);
        source.Settings.QualityProtocol.Should().Be(QualityProtocol.STRING_ENUM);
    }

    private sealed class Empty : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"timestamps\":[]}", Encoding.UTF8, "application/json"),
            });
    }
}
