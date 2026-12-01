using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Traverse.IngestionService.Backfill;
using Xunit;

namespace Traverse.Tests.IngestionService.Backfill;

/// <summary>CHG-241 (DEF-1, owner decision Q1): the runner fills every empty 5 s slot, once, and never a slot our historian
/// holds; an hour is skipped whole only when no slot is empty. Plant hour: <see cref="PlantHour"/>.</summary>
public class BackfillRunnerSlotTests
{
    private readonly FakeSources _sources = new();
    private readonly FakeHistorian _ours = new();
    private readonly FakeRegistry _registry = new();
    private readonly FakeRunStore _store = new();
    private readonly FakePublisher _publisher = new();
    private readonly FakeRunClock _clock = new();
    private readonly Dictionary<long, long> _tuples;

    public BackfillRunnerSlotTests()
    {
        _registry.Loops.Add(Bf.Loop(PlantHour.LoopId));
        _sources.History.Points[PlantHour.LoopId] = PlantHour.Ot(PlantHour.From, PlantHour.To);
        _tuples = PlantHour.TupleBySlot(_sources.History.Points[PlantHour.LoopId], PlantHour.From, PlantHour.To);
        // The historian writer: whatever Kafka acknowledged lands in our historian.
        _clock.OnDelay = _ => _ours.Add(PlantHour.LoopId, _publisher.Delivered.Select(t => t.EventTsMs));
    }

    private BackfillRunner Runner() => new(_store, _sources, _registry, _ours, new BackfillPreviewer(_ours), () => _publisher,
        new FakeRollup(), _clock, Bf.Options, NullLogger<BackfillRunner>.Instance);

    private async Task<BackfillRunRow> RunHourAsync()
    {
        var id = (await _store.TryStartAsync(new NewBackfillRun(Bf.SourceId, new[] { PlantHour.LoopId }, PlantHour.From,
            PlantHour.To, BackfillTriggers.Manual, "tester"), default)).BackfillId!.Value;
        (await Runner().RunOnceAsync(default)).Should().BeTrue();
        return _store.Rows.Single(r => r.BackfillId == id);
    }

    private List<long> Live(int empty, int doubled, int coincide = 0)
    {
        var live = PlantHour.LiveRows(_tuples, empty, doubled, coincide);
        _ours.Add(PlantHour.LoopId, live);
        return live;
    }

    private static int PreviewToLoad(BackfillRunRow row) => JsonDocument.Parse(row.Preview!).RootElement.GetProperty("loops")[0]
        .GetProperty("hours").EnumerateArray().Sum(h => h.GetProperty("toLoad").GetInt32());

    private HashSet<long> OurSlots() => PlantHour.SlotsOf(_ours.Held[PlantHour.LoopId]);

    [Fact]
    public async Task Reproduces_DEF1_and_publishes_only_into_empty_slots()
    {
        var live = Live(empty: 40, doubled: 0, coincide: 172);   // 680 rows in 680 slots, 172 on the joiner's exact ms
        _tuples.Should().HaveCount(720);
        PlantHour.OldRulePublishes(_tuples, live).Should().Be(548, "v2.10.1 published 548 and skipped 172 (DEF-1)");
        var liveSlots = PlantHour.SlotsOf(live);

        var row = await RunHourAsync();

        row.PublishedCount.Should().Be(40);
        row.SkippedCount.Should().Be(680);
        _publisher.Delivered.Select(t => BackfillSlots.SlotOf(t.EventTsMs, PlantHour.Grid))
            .Should().OnlyHaveUniqueItems().And.NotIntersectWith(liveSlots);
        _store.Hours.Should().ContainSingle().Which.Should()
            .Be(new BackfillRunHour(row.BackfillId, PlantHour.LoopId, PlantHour.From, HeldBefore: 680, Published: 40));
        _ours.Held[PlantHour.LoopId].Should().HaveCount(720);
        OurSlots().Should().HaveCount(720);
        row.State.Should().Be(BackfillStates.Loaded);
        PreviewToLoad(row).Should().Be(40, "the preview's to-load is what the run publishes");
    }

    [Fact]
    public async Task Fills_every_empty_slot_when_live_doubles_slots()
    {
        var live = Live(empty: 90, doubled: 38);   // 668 rows in 630 slots
        live.Should().HaveCount(668);
        var liveSlots = PlantHour.SlotsOf(live);

        var row = await RunHourAsync();

        row.PublishedCount.Should().Be(90);
        row.SkippedCount.Should().Be(630);
        _publisher.Delivered.Select(t => BackfillSlots.SlotOf(t.EventTsMs, PlantHour.Grid))
            .Should().OnlyHaveUniqueItems().And.NotIntersectWith(liveSlots);
        _publisher.Delivered.Should().OnlyContain(t => _tuples.ContainsValue(t.EventTsMs), "raw OT times, never grid times");
        _ours.Held[PlantHour.LoopId].Should().HaveCount(758);
        OurSlots().Should().HaveCount(720);
        PreviewToLoad(row).Should().Be(90);
    }

    [Fact]
    public async Task An_hour_with_720_rows_but_empty_slots_is_not_skipped_whole()
    {
        Live(empty: 20, doubled: 25).Should().HaveCount(725, "725 rows in 700 slots: v2.10.1 skipped the hour whole");

        var row = await RunHourAsync();

        _sources.History.Reads.Should().ContainSingle();
        row.PublishedCount.Should().Be(20);
        OurSlots().Should().HaveCount(720);
    }

    [Fact]
    public async Task An_hour_with_every_slot_held_is_skipped_whole_without_reading_OT()
    {
        Live(empty: 0, doubled: 70).Should().HaveCount(790);   // 790 rows in 720 slots

        var row = await RunHourAsync();

        _sources.History.Reads.Should().BeEmpty();
        row.PublishedCount.Should().Be(0);
        row.SkippedCount.Should().Be(720, "every slot of the hour counts as already here");
        PreviewToLoad(row).Should().Be(0);
    }

    [Fact]
    public async Task Two_joined_samples_in_one_slot_publish_once()
    {
        // PV exactly on a boundary B and 2 s after it: the ticks at B and B + 5 s both land in slot [B, B + 5 s).
        var b = PlantHour.From + 100 * 5000;
        _sources.History.Points[PlantHour.LoopId] = PlantHour.Ot(PlantHour.From, PlantHour.To)
            .Where(p => p.Parameter != "PV").Concat(new[]
            {
                new OtParameterPoint("PV", b, 41, null, "GOOD"), new OtParameterPoint("PV", b + 2000, 42, null, "GOOD"),
            }).ToList();

        var row = await RunHourAsync();

        _publisher.Delivered.Select(t => t.EventTsMs).Should().Equal(b);
        row.PublishedCount.Should().Be(1);
        row.SkippedCount.Should().Be(1);
        PreviewToLoad(row).Should().Be(1);
    }

    [Fact]
    public async Task A_second_run_over_a_filled_hour_publishes_nothing()
    {
        Live(empty: 90, doubled: 38);
        (await RunHourAsync()).PublishedCount.Should().Be(90);
        var reads = _sources.History.Reads.Count;
        var delivered = _publisher.Delivered.Count;

        var second = await RunHourAsync();

        second.PublishedCount.Should().Be(0);
        _publisher.Delivered.Should().HaveCount(delivered);
        _sources.History.Reads.Should().HaveCount(reads, "every slot is held now: the OT side is not read again");
        PreviewToLoad(second).Should().Be(0);
    }

    [Fact]
    public async Task On_change_members_carry_their_last_OT_value_before_the_window()
    {
        Live(empty: 90, doubled: 38);

        await RunHourAsync();

        _publisher.Delivered.Should().NotBeEmpty().And.OnlyContain(t => t.Sp == 45.0 && t.Op == 30.0);
    }
}
