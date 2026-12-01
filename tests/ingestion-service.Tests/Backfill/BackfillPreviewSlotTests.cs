using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Traverse.IngestionService.Backfill;
using Xunit;

namespace Traverse.Tests.IngestionService.Backfill;

/// <summary>CHG-241 (DEF-1b): the preview counts slots. inOurs = slots we hold, toLoad = empty slots with OT PV data, which
/// is what the run publishes. Plus the slot helper itself.</summary>
public class BackfillPreviewSlotTests
{
    private readonly FakeSources _sources = new();
    private readonly FakeHistorian _ours = new();
    private readonly FakeRegistry _registry = new();

    private async Task<PreviewHour> PreviewHourAsync(int empty, int doubled, int coincide = 0)
    {
        _registry.Loops.Add(Bf.Loop(PlantHour.LoopId));
        var ot = PlantHour.Ot(PlantHour.From, PlantHour.To);
        _sources.History.Points[PlantHour.LoopId] = ot;
        _ours.Add(PlantHour.LoopId, PlantHour.LiveRows(PlantHour.TupleBySlot(ot, PlantHour.From, PlantHour.To), empty, doubled, coincide));
        var api = new BackfillApi(new FakeRunStore(), _sources, _registry, new BackfillPreviewer(_ours), new FakeRunClock(),
            Bf.Options, new FakeAudit());
        var r = await api.PreviewAsync(Bf.Request(Bf.From, Bf.From.AddHours(1), PlantHour.LoopId), default);
        return ((BackfillPreviewResult)((IValueHttpResult)r).Value!).Loops.Single().Hours.Single();
    }

    [Fact]
    public async Task Preview_toLoad_counts_empty_slots_not_missing_samples()
    {
        // 668 live rows in 630 slots: 90 slots are empty. v2.10.1 said min(720, 2400) - 668 = 52.
        var hour = await PreviewHourAsync(empty: 90, doubled: 38);

        hour.Should().Be(new PreviewHour("2026-11-27T08:00:00.000Z", Expected: 720, OnOt: 2400, InOurs: 630, ToLoad: 90));
    }

    [Fact]
    public async Task Preview_of_the_DEF1_hour_is_40()
    {
        var hour = await PreviewHourAsync(empty: 40, doubled: 0, coincide: 172);   // 680 rows in 680 slots

        hour.Should().Be(new PreviewHour("2026-11-27T08:00:00.000Z", 720, 2400, 680, 40));
    }

    [Fact]
    public async Task Preview_of_an_hour_whose_every_slot_is_held_is_nothing_to_load_however_many_rows()
    {
        var hour = await PreviewHourAsync(empty: 0, doubled: 70);   // 790 rows in 720 slots

        hour.Should().Be(new PreviewHour("2026-11-27T08:00:00.000Z", 720, 2400, 720, 0));
    }

    [Fact]
    public void A_slot_is_the_epoch_aligned_grid_step()
    {
        var f = PlantHour.From;
        BackfillSlots.SlotOf(f, 5).Should().Be(f);
        BackfillSlots.SlotOf(f + 4999, 5).Should().Be(f);
        BackfillSlots.SlotOf(f + 5000, 5).Should().Be(f + 5000);
        BackfillSlots.Cover(f + 2300, f + 21_000, 5).Should().Be((f, f + 25_000), "whole slots meeting the range");
        BackfillSlots.Meeting(f, f + Bf.Hour, 5).Should().HaveCount(720);
        BackfillSlots.Meeting(f, f + Bf.Hour, 10).Should().HaveCount(360);
    }

    [Fact]
    public void Each_slot_belongs_to_one_hour_chunk_of_a_range()
    {
        var f = PlantHour.From;
        var range = f + 2300;   // a gap range starting inside a slot
        BackfillSlots.Owned(range, f + Bf.Hour, range, 5).First().Should().Be(f, "the first chunk owns the slot the range starts in");
        BackfillSlots.Owned(range, f + Bf.Hour, range, 5).Should().HaveCount(720);
        BackfillSlots.Owned(f + Bf.Hour + 2300, f + 2 * Bf.Hour, range, 5).First().Should().Be(f + Bf.Hour + 5000);
        BackfillSlots.Owned(f, f + Bf.Hour, f, 5).Should().Equal(BackfillSlots.Meeting(f, f + Bf.Hour, 5));
    }

    [Fact]
    public void Slots_per_hour_count_slots_not_rows()
    {
        var f = PlantHour.From;
        var rows = Enumerable.Range(0, 573).Select(k => f + k * 5000L + 1200)                     // hour 1: 573 rows, 573 slots
            .Concat(Enumerable.Range(0, 720).SelectMany(k => new[] { f + Bf.Hour + k * 5000L + 300, f + Bf.Hour + k * 5000L + 3300 }))
            .ToList();                                                                              // hour 2: 1440 rows, 720 slots

        var perHour = BackfillSlots.PerHour(BackfillSlots.Occupied(rows, 5), f, f + 2 * Bf.Hour, 5);

        perHour.Should().Equal(new Dictionary<long, int> { [f] = 573, [f + Bf.Hour] = 720 });
    }

    [Fact]
    public void Per_slot_counts_are_read_in_spans_of_at_most_12_hours_and_10000_slots()
    {
        var f = PlantHour.From;

        BackfillSlots.QuerySpans(f, f + Bf.Hour, 5).Should().Equal((f, f + Bf.Hour));
        BackfillSlots.QuerySpans(f, f + 24 * Bf.Hour, 5).Should().Equal((f, f + 12 * Bf.Hour), (f + 12 * Bf.Hour, f + 24 * Bf.Hour));
        BackfillSlots.QuerySpans(f, f + 7 * 24 * Bf.Hour, 5).Should().HaveCount(14);
        BackfillSlots.QuerySpans(f, f + 12 * Bf.Hour, 1).Should().OnlyContain(s => (s.ToMs - s.FromMs) / 1000 <= 10_000);
        BackfillSlots.QuerySpans(f + 2300, f + 21_000, 5).Should().Equal((f, f + 25_000));
    }

    [Fact]
    public void A_sample_is_published_only_into_an_empty_slot_not_yet_claimed()
    {
        var f = PlantHour.From;
        var occupied = new HashSet<long> { f };
        var claimed = new HashSet<long>();

        BackfillSlots.TryClaim(f + 3000, 5, occupied, claimed).Should().BeFalse("we hold that slot");
        BackfillSlots.TryClaim(f + 5100, 5, occupied, claimed).Should().BeTrue();
        BackfillSlots.TryClaim(f + 9900, 5, occupied, claimed).Should().BeFalse("this run already published into it");
    }
}
