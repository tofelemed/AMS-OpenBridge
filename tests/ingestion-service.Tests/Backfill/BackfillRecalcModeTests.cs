using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Traverse.IngestionService.Backfill;
using Traverse.Tests.IngestionService.Gaps;
using Xunit;

namespace Traverse.Tests.IngestionService.Backfill;

/// <summary>CHG-228 Task 1.5c: Backfill:RecalcMode (FILL_GAPS | RECALCULATE_ALL, default RECALCULATE_ALL) is the mode of every
/// new run, whatever started it. Raw loading is unchanged; the mode is stored in backfill_run.mode and sent in the run event.</summary>
[Collection("late-samples")]
public class BackfillRecalcModeTests
{
    private static BackfillOptions Mode(string mode) => new(RecalcMode: BackfillModes.Parse(mode));

    private static BackfillOptions FromConfig(string? value)
    {
        var data = new Dictionary<string, string?>();
        if (value is not null) data["Backfill:RecalcMode"] = value;
        return BackfillOptions.From(new ConfigurationBuilder().AddInMemoryCollection(data).Build());
    }

    [Fact]
    public void Default_is_RECALCULATE_ALL_when_the_setting_is_absent_or_unknown()
    {
        new BackfillOptions().RecalcMode.Should().Be("RECALCULATE_ALL");
        FromConfig(null).RecalcMode.Should().Be("RECALCULATE_ALL");
        FromConfig("").RecalcMode.Should().Be("RECALCULATE_ALL");
        FromConfig("nonsense").RecalcMode.Should().Be("RECALCULATE_ALL");
        new BackfillRunRow().Mode.Should().Be("RECALCULATE_ALL");
        new NewBackfillRun(Bf.SourceId, new[] { "A" }, 1, 2, BackfillTriggers.Manual, "u").Mode.Should().Be("RECALCULATE_ALL");
    }

    [Theory]
    [InlineData("FILL_GAPS", "FILL_GAPS")]
    [InlineData(" fill_gaps ", "FILL_GAPS")]
    [InlineData("RECALCULATE_ALL", "RECALCULATE_ALL")]
    [InlineData("recalculate_all", "RECALCULATE_ALL")]
    public void Setting_is_read_from_configuration(string text, string expected) =>
        FromConfig(text).RecalcMode.Should().Be(expected);

    [Theory]
    [InlineData("RECALCULATE_ALL")]
    [InlineData("FILL_GAPS")]
    public async Task Manual_start_stores_the_configured_mode_and_the_client_cannot_choose(string mode)
    {
        var store = new FakeRunStore();
        var registry = new FakeRegistry();
        registry.Loops.Add(Bf.Loop("FIC101"));
        var api = new BackfillApi(store, new FakeSources(), registry, new BackfillPreviewer(new FakeHistorian()),
            new FakeRunClock(), Mode(mode), new FakeAudit());

        var result = await api.StartAsync(Bf.Request(Bf.From, Bf.From.AddHours(2), "FIC101"), "alice", default);

        ((Microsoft.AspNetCore.Http.IStatusCodeHttpResult)result).StatusCode.Should().Be(202);
        store.Rows.Single().Mode.Should().Be(mode);
        typeof(BackfillRequest).GetProperties().Select(p => p.Name).Should().NotContain(n => n.Contains("Mode"));
        var json = JsonSerializer.Serialize(BackfillRunDto.From(store.Rows.Single()),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        JsonDocument.Parse(json).RootElement.GetProperty("mode").GetString().Should().Be(mode);
    }

    [Theory]
    [InlineData("RECALCULATE_ALL")]
    [InlineData("FILL_GAPS")]
    public async Task Auto_run_gets_the_configured_mode(string mode)
    {
        var rig = new AutoBackfillRig { Backfill = Mode(mode) };
        rig.Add("FIC101", rig.NowMs - 3 * AutoBackfillRig.Hour, rig.NowMs - 2 * AutoBackfillRig.Hour);
        rig.OtHolds(0.95);

        await rig.CheckAsync();

        rig.Runs.Rows.Should().ContainSingle().Which.Should().BeEquivalentTo(new { Trigger = BackfillTriggers.Auto, Mode = mode });
    }

    [Theory]
    [InlineData("RECALCULATE_ALL")]
    [InlineData("FILL_GAPS")]
    public async Task Late_live_run_gets_the_configured_mode_and_its_run_event_carries_it(string mode)
    {
        var rig = new LateRig { Backfill = Mode(mode) };
        rig.SeedRow(LateRig.T - LateRig.Min);
        var router = rig.Router();
        rig.Clock.OnDelay = _ => rig.Ours.Add("FIC101", rig.Publisher.Delivered.Select(t => t.EventTsMs));   // the writer lags
        LateRig.Offer(router, LateRig.Burst(LateRig.T, LateRig.T + 10 * LateRig.Min));

        await rig.At(router, TimeSpan.Zero);
        await rig.At(router, TimeSpan.FromSeconds(60));
        await rig.At(router, TimeSpan.FromMinutes(10));

        rig.LateRuns().Should().ContainSingle().Which.Mode.Should().Be(mode);
        var evt = rig.Publisher.Events.Should().ContainSingle().Subject;
        evt.Mode.Should().Be(mode);
        JsonDocument.Parse(evt.ToJson()).RootElement.GetProperty("mode").GetString().Should().Be(mode);
    }
}
