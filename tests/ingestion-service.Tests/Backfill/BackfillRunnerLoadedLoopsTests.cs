using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Traverse.IngestionService.Backfill;
using Xunit;

namespace Traverse.Tests.IngestionService.Backfill;

/// <summary>
/// CHG-228 Task 1.2g: an AUTO or LATE_LIVE run announces LOADED for the loops that published a sample in the run, so
/// cplm-api does not recalculate loops whose historian did not change. A MANUAL run still names all its loops, and an
/// empty run that overlaps a FAILED run which published names the loops it shares with it.
/// </summary>
public class BackfillRunnerLoadedLoopsTests
{
    private static readonly string[] Loops = { "FIC101", "FIC102", "FIC103", "FIC104", "FIC105" };
    private readonly FakeSources _sources = new();
    private readonly FakeHistorian _ours = new();
    private readonly FakeRegistry _registry = new();
    private readonly FakeRunStore _store = new();
    private readonly FakePublisher _publisher = new();
    private readonly FakeRunClock _clock = new();

    public BackfillRunnerLoadedLoopsTests()
    {
        foreach (var l in Loops) _registry.Loops.Add(Bf.Loop(l));
        // The OT side holds data for FIC102 and FIC104 only.
        foreach (var l in new[] { "FIC102", "FIC104" })
            _sources.History.Points[l] = Bf.Series(Bf.FromMs - Bf.Hour, Bf.FromMs + 4 * Bf.Hour);
        _publisher.AfterFlush = _ =>   // the historian writer lands what was delivered
        {
            foreach (var g in _publisher.Delivered.GroupBy(t => t.LoopId)) _ours.Add(g.Key, g.Select(t => t.EventTsMs));
        };
    }

    private BackfillRunner Runner() => new(_store, _sources, _registry, _ours, new BackfillPreviewer(_ours), () => _publisher,
        new FakeRollup(), _clock, Bf.Options, NullLogger<BackfillRunner>.Instance);

    private Guid Start(string trigger) => _store.TryStartAsync(new NewBackfillRun(Bf.SourceId, Loops, Bf.FromMs,
        Bf.FromMs + 2 * Bf.Hour, trigger, "tester"), default).Result.BackfillId!.Value;

    [Fact]
    public async Task An_auto_run_of_5_loops_in_which_2_published_announces_those_2()
    {
        var id = Start(BackfillTriggers.Auto);

        await Runner().RunOnceAsync(default);

        var row = _store.Rows.Single(r => r.BackfillId == id);
        row.State.Should().Be(BackfillStates.Loaded);
        row.LoopIds.Should().Equal(Loops, "the register keeps the run's full loop list");
        _publisher.Events.Should().ContainSingle().Which.LoopIds.Should().BeEquivalentTo(new[] { "FIC102", "FIC104" });
    }

    [Fact]
    public async Task A_manual_run_with_nothing_published_for_3_of_5_loops_announces_all_5()
    {
        Start(BackfillTriggers.Manual);

        await Runner().RunOnceAsync(default);

        _publisher.Events.Should().ContainSingle().Which.LoopIds.Should().Equal(Loops);
    }

    [Fact]
    public async Task An_empty_auto_run_that_overlaps_a_failed_run_announces_the_shared_loops()
    {
        foreach (var l in new[] { "FIC102", "FIC104" })
            _ours.Add(l, BackfillJoiner.Join(Bf.Loop(l), "", _sources.History.Points[l], Bf.FromMs, Bf.FromMs + 2 * Bf.Hour,
                new Traverse.IngestionService.Models.LoopIngestConfig().Resolve(), "x").Select(t => t.EventTsMs));
        _store.Rows.Add(new BackfillRunRow
        {
            BackfillId = Guid.NewGuid(), DataSourceId = Bf.SourceId, LoopIds = new[] { "FIC104", "FIC999" },
            FromMs = Bf.FromMs, ToMs = Bf.FromMs + Bf.Hour, State = BackfillStates.Failed, Trigger = BackfillTriggers.Auto,
            PublishedCount = 50, Error = BackfillVerifier.NotConfirmed, CreatedAt = Bf.Now.UtcDateTime.AddHours(-1),
        });
        var id = Start(BackfillTriggers.Auto);

        await Runner().RunOnceAsync(default);

        _store.Rows.Single(r => r.BackfillId == id).State.Should().Be(BackfillStates.Loaded);
        _publisher.Events.Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            State = "LOADED", Published = 0L, LoopIds = new[] { "FIC104" },
        });
    }

    [Fact]
    public async Task An_auto_run_with_nothing_published_and_no_overlap_still_ends_DONE_nothing_to_load()
    {
        _sources.History.Points.Clear();

        var id = Start(BackfillTriggers.Auto);
        await Runner().RunOnceAsync(default);

        _store.Rows.Single(r => r.BackfillId == id).Should()
            .BeEquivalentTo(new { State = BackfillStates.Done, Error = BackfillVerifier.NothingToLoad });
        _publisher.Events.Should().BeEmpty();
    }

    [Fact]
    public async Task A_late_run_announces_only_the_loop_that_published()
    {
        var rig = new LateRig();
        rig.SeedRow(LateRig.T - LateRig.Min);
        rig.SeedRow(LateRig.T - LateRig.Min, loopId: "FIC102");
        var fresh = LateRig.Burst(LateRig.T, LateRig.T + 5 * LateRig.Min);
        var held = LateRig.Burst(LateRig.T, LateRig.T + 5 * LateRig.Min);
        rig.Ours.Add("FIC102", rig.Expected(held, "FIC102"));   // a re-flush of what we hold
        rig.Clock.OnDelay = _ => rig.Ours.Add("FIC101", rig.Publisher.Delivered.Select(t => t.EventTsMs));
        var router = rig.Router();
        LateRig.Offer(router, fresh);
        LateRig.Offer(router, held, "FIC102");

        await rig.At(router, TimeSpan.Zero);
        await rig.At(router, TimeSpan.FromSeconds(60));
        await rig.At(router, TimeSpan.FromMinutes(10));

        var run = rig.LateRuns().Should().ContainSingle().Subject;
        run.State.Should().Be(BackfillStates.Loaded);
        run.LoopIds.Should().BeEquivalentTo(new[] { "FIC101", "FIC102" });
        rig.Publisher.Events.Should().ContainSingle().Which.LoopIds.Should().Equal("FIC101");
    }

    private void FailedRun(string loop) => _store.Rows.Add(new BackfillRunRow
    {
        BackfillId = Guid.NewGuid(), DataSourceId = Bf.SourceId, LoopIds = new[] { loop }, FromMs = Bf.FromMs,
        ToMs = Bf.FromMs + Bf.Hour, State = BackfillStates.Failed, Trigger = BackfillTriggers.Auto, PublishedCount = 50,
        Error = BackfillVerifier.NotConfirmed, CreatedAt = Bf.Now.UtcDateTime.AddHours(-1),
    });

    [Fact]
    public async Task A_partial_run_also_announces_a_loop_it_shares_with_a_failed_run_that_published()
    {
        // FIC104 loaded nothing here (a failed run already put its samples in): FIC102 published, FIC104 is a shared loop.
        var held = BackfillJoiner.Join(Bf.Loop("FIC104"), "", _sources.History.Points["FIC104"], Bf.FromMs, Bf.FromMs + 2 * Bf.Hour,
            new Traverse.IngestionService.Models.LoopIngestConfig().Resolve(), "x").Select(t => t.EventTsMs);
        _ours.Add("FIC104", held);
        FailedRun("FIC104");
        Start(BackfillTriggers.Auto);

        await Runner().RunOnceAsync(default);

        _publisher.Events.Should().ContainSingle().Which.LoopIds.Should().BeEquivalentTo(new[] { "FIC102", "FIC104" });
    }

    [Fact]
    public async Task A_run_resumed_after_a_restart_announces_the_loops_it_published_before_it()
    {
        // The row and its hour rows were persisted before the restart; the new process only verifies and announces.
        var id = Guid.NewGuid();
        _store.Rows.Add(new BackfillRunRow
        {
            BackfillId = id, DataSourceId = Bf.SourceId, LoopIds = Loops, FromMs = Bf.FromMs, ToMs = Bf.FromMs + 2 * Bf.Hour,
            State = BackfillStates.Verifying, Trigger = BackfillTriggers.Auto, PublishedCount = 10, CreatedAt = Bf.Now.UtcDateTime,
        });
        _store.Hours.Add(new BackfillRunHour(id, "FIC104", Bf.FromMs, 0, 10));
        _ours.Add("FIC104", Enumerable.Range(0, 10).Select(i => Bf.FromMs + i * 5000L));

        await Runner().RunOnceAsync(default);

        _store.Rows.Single(r => r.BackfillId == id).State.Should().Be(BackfillStates.Loaded);
        _publisher.Events.Should().ContainSingle().Which.LoopIds.Should().Equal("FIC104");
    }
}
