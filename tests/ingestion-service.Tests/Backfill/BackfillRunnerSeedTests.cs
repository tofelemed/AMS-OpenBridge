using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Traverse.IngestionService.Backfill;
using Traverse.IngestionService.Models;
using Traverse.IngestionService.Pipeline;
using Xunit;

namespace Traverse.Tests.IngestionService.Backfill;

/// <summary>CHG-241 (rca-F F5): the run reads each loop's OT seeds once per run and carries them hour to hour, and the
/// device reader seeds only the measurements the device has. Each seed statement reaches back up to 400 days.</summary>
public class BackfillRunnerSeedTests
{
    private readonly FakeSources _sources = new();
    private readonly FakeHistorian _ours = new();
    private readonly FakeRegistry _registry = new();
    private readonly FakeRunStore _store = new();
    private readonly FakePublisher _publisher = new();
    private readonly FakeRunClock _clock = new();

    public BackfillRunnerSeedTests()
    {
        _registry.Loops.Add(Bf.Loop("FIC101"));
        // PV, SP and OP every 5 s, MODE once at the start (an on-change member that must be carried through 24 hours).
        _sources.History.Points["FIC101"] = Bf.Series(Bf.FromMs - Bf.Hour, Bf.FromMs + 25 * Bf.Hour);
        _clock.OnDelay = _ => _ours.Add("FIC101", _publisher.Delivered.Select(t => t.EventTsMs));
    }

    private async Task RunAsync(int hours)
    {
        await _store.TryStartAsync(new NewBackfillRun(Bf.SourceId, new[] { "FIC101" }, Bf.FromMs, Bf.FromMs + hours * Bf.Hour,
            BackfillTriggers.Manual, "tester"), default);
        await new BackfillRunner(_store, _sources, _registry, _ours, new BackfillPreviewer(_ours), () => _publisher, new FakeRollup(),
            _clock, Bf.Options, NullLogger<BackfillRunner>.Instance).RunOnceAsync(default);
    }

    private List<long> Expected(long from, long to) => BackfillJoiner.Join(Bf.Loop("FIC101"), "",
        _sources.History.Points["FIC101"], from, to, new LoopIngestConfig().Resolve(), "x").Select(t => t.EventTsMs).ToList();

    [Fact]
    public async Task Seeds_are_read_once_per_loop_per_run_and_carried_hour_to_hour()
    {
        await RunAsync(24);

        _sources.History.SeedReads.Should().Be(1, "v2.10.1 read them 24 times, once per loop-hour");
        _sources.History.Reads.Should().HaveCount(24);
        _publisher.Delivered.Select(t => t.EventTsMs).Should().Equal(Expected(Bf.FromMs, Bf.FromMs + 24 * Bf.Hour),
            "the carried seeds give exactly the samples of one continuous replay");
        _publisher.Delivered.Should().OnlyContain(t => t.Sp == 42);
        _publisher.Delivered.Select(t => t.Mode).Distinct().Should().ContainSingle()
            .Which.Should().NotBe("UNKNOWN", "MODE, set once before the window, is carried through all 24 hours");
    }

    [Fact]
    public async Task After_an_hour_that_was_not_read_the_seeds_are_read_afresh()
    {
        _ours.Add("FIC101", Expected(Bf.FromMs + Bf.Hour, Bf.FromMs + 2 * Bf.Hour));   // hour 2 held in full: not read

        await RunAsync(3);

        _sources.History.SeedReads.Should().Be(2, "hour 1, then hour 3 after the hour that was skipped whole");
        _publisher.Delivered.Select(t => t.EventTsMs).Should().Equal(
            Expected(Bf.FromMs, Bf.FromMs + Bf.Hour).Concat(Expected(Bf.FromMs + 2 * Bf.Hour, Bf.FromMs + 3 * Bf.Hour)));
    }

    [Fact]
    public void A_NaN_never_replaces_the_carried_value_and_only_the_mode_may_be_text()
    {
        var s = new LoopIngestConfig().Resolve();
        var points = new[]
        {
            new OtParameterPoint("SP", 1000, 42, "42", null), new OtParameterPoint("SP", 2000, double.NaN, "NaN", null),
            new OtParameterPoint("OP", 1000, 30, "30", null), new OtParameterPoint("OP", 2000, null, "bad", null),
            new OtParameterPoint("MODE", 2000, null, "AUT", null), new OtParameterPoint("PV", 9000, 40, "40", null),
        };

        var carry = SeedCarry.After(points, 10_000, s);   // next hour from 10 s: its prior boundary is 5 s

        carry.NextFromMs.Should().Be(10_000);
        carry.Seeds.Select(p => (p.Parameter, p.TsMs)).Should().BeEquivalentTo(new[] { ("SP", 1000L), ("OP", 1000L), ("MODE", 2000L) },
            "PV at 9 s is past the prior boundary: the next hour reads it itself");
    }

    [Fact]
    public async Task The_device_reader_seeds_only_the_measurements_the_device_has()
    {
        const string dev = "root.traverse.ua.cpa.U100_PowderProduction.FIC10401";
        var sqls = new List<string>();
        var handler = new Handler(sqls, sql => sql.StartsWith("SHOW DEVICES", StringComparison.Ordinal)
            ? "{\"column_names\":[\"Device\"],\"values\":[[\"" + dev + "\"]]}"
            : sql.StartsWith("SHOW TIMESERIES", StringComparison.Ordinal)
                ? "{\"column_names\":[\"Timeseries\",\"Alias\"],\"values\":[[\"" + string.Join("\",\"", new[] { "PV", "SP", "OP", "MODE" }.Select(m => dev + "." + m)) + "\"],[null,null,null,null]]}"
                : "{\"timestamps\":[]}");
        var source = new OtHistorySource(new IotDbRestQueryClient(new HttpClient(handler), new IotDbEndpoint("http://ot:18080", "r", "x")),
            new OtIotDbLayout("root.traverse.ua.cpa.**.{loop}"), "", "", 10_000, new LoopIngestConfig().Resolve().ParamRoles,
            new OtDeviceDirectory(), "seeds");
        var loop = new RegistryLoop("FIC10401", "uuid", "marun", "hdpe", "u1", "FLOW", true);

        await foreach (var _ in source.ReadSeedAsync(loop, Bf.FromMs, default)) { }

        sqls.Should().Contain($"SHOW TIMESERIES {dev}.*");
        sqls.Where(s => s.Contains("DESC LIMIT 10")).Select(s => s.Split(' ')[1]).Should().Equal(new[] { "PV", "SP", "OP", "MODE" },
            "SV, MV, VP and the extras the device lacks are not asked for (11 statements before)");
    }

    private sealed class Handler(List<string> sqls, Func<string, string> reply) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var sql = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement.GetProperty("sql").GetString()!;
            sqls.Add(sql);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply(sql), Encoding.UTF8, "application/json") };
        }
    }
}
