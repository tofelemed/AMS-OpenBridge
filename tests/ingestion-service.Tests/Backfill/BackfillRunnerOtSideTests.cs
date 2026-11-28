using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Traverse.IngestionService.Backfill;
using Xunit;

namespace Traverse.Tests.IngestionService.Backfill;

/// <summary>CHG-228 Task 1.2c - the runner and the OT side: a device that vanishes mid-run is skipped with its reason
/// (never marked done), and a loaded run is verified without asking the OT side.</summary>
public class BackfillRunnerOtSideTests
{
    private readonly FakeSources _sources = new();
    private readonly FakeHistorian _ours = new();
    private readonly FakeRegistry _registry = new();
    private readonly FakeRunStore _store = new();
    private readonly FakePublisher _publisher = new();
    private readonly FakeRunClock _clock = new();

    public BackfillRunnerOtSideTests()
    {
        _registry.Loops.Add(Bf.Loop("FIC101"));
        _sources.History.Points["FIC101"] = Bf.Series(Bf.FromMs - Bf.Hour, Bf.FromMs + 4 * Bf.Hour);
        _clock.OnDelay = _ => _ours.Add("FIC101", _publisher.Delivered.Select(t => t.EventTsMs));
    }

    private BackfillRunner Runner() => new(_store, _sources, _registry, _ours, new BackfillPreviewer(_ours),
        () => _publisher, new FakeRollup(), _clock, Bf.Options, NullLogger<BackfillRunner>.Instance);

    private Guid Start(int hours) => _store.TryStartAsync(new NewBackfillRun(Bf.SourceId, new[] { "FIC101" }, Bf.FromMs,
        Bf.FromMs + hours * Bf.Hour, BackfillTriggers.Manual, "tester"), default).Result.BackfillId!.Value;

    [Fact]
    public async Task A_device_that_doubles_mid_run_skips_the_loop_with_a_reason_and_never_marks_the_hour_done()
    {
        var id = Start(3);
        // The device is found twice as soon as the first hour has been delivered.
        _sources.History.SkipFor = (_, _) => _publisher.Delivered.Count > 0 ? OtDeviceDirectory.FoundTwice : null;

        await Runner().RunOnceAsync(default);

        var row = _store.Rows.Single(r => r.BackfillId == id);
        row.State.Should().Be(BackfillStates.Loaded);
        row.PublishedCount.Should().Be(720, "only the first hour was loaded");
        row.SkippedCount.Should().Be(2 * 720, "the two later hours are counted as skipped");
        row.Error.Should().Contain("FIC101").And.Contain(OtDeviceDirectory.FoundTwice);
        _sources.History.Reads.Should().HaveCount(1, "the skipped hours were not read, so none was marked done");
        BackfillCursor.FromJson(row.Cursor).IsDone("FIC101", Bf.FromMs + Bf.Hour).Should().BeFalse();
    }

    [Fact]
    public async Task A_device_lost_between_the_check_and_the_read_skips_the_loop_instead_of_failing_the_run()
    {
        var id = Start(3);
        _sources.History.ReadUnresolved = () => _publisher.Delivered.Count > 0 ? OtDeviceDirectory.NotFound : null;

        await Runner().RunOnceAsync(default);

        var row = _store.Rows.Single(r => r.BackfillId == id);
        row.State.Should().Be(BackfillStates.Loaded);
        row.PublishedCount.Should().Be(720);
        row.SkippedCount.Should().Be(2 * 720);
        row.Error.Should().Contain("FIC101").And.Contain(OtDeviceDirectory.NotFound);
        BackfillCursor.FromJson(row.Cursor).IsDone("FIC101", Bf.FromMs + Bf.Hour).Should().BeFalse();
    }

    [Fact]
    public async Task A_loaded_run_is_verified_while_the_OT_side_is_unreachable()
    {
        var id = Start(2);
        _store.Rows.Single().State = BackfillStates.Verifying;
        _sources.History.SkipFor = (_, _) => throw new HttpRequestException("OT IoTDB is down");
        _sources.History.CountFails = new HttpRequestException("OT IoTDB is down");

        await Runner().RunOnceAsync(default);

        _store.Rows.Single(r => r.BackfillId == id).State.Should().Be(BackfillStates.Loaded);
        _sources.History.SkipChecks.Should().Be(0, "verifying reads only our historian");
        _publisher.Events.Should().ContainSingle(e => e.State == BackfillStates.Loaded);
    }
}
