// CHG-235 (data-gap backfill, Tasks 4.1 / 4.1b): the rig the episode rebuild tests share - the in-memory episode table and
// rows (BackfillEpisodeFakes), the real gate shared with a simulated live service, and a grid of 15-minute marks closing
// 4 h windows. Moved here from BackfillEpisodeRebuilderTests (4.1) so the RECALCULATE_ALL tests (4.1b) use the same one.
using FluentAssertions;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Backfill;
using static Traverse.CplmApi.Tests.Backfill.BackfillRecalcPlannerTests;

namespace Traverse.CplmApi.Tests.Backfill;

internal sealed class EpisodeRig
{
    public const string LoopId = "FIC-101";
    public const string Kind = "4h";
    public static readonly DateTime T0 = new(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>The 15-minute mark i.</summary>
    public static DateTime M(int i) => T0.AddMinutes(15 * i);

    /// <summary>A 4 h window ending at mark i, fully supported; a clear result needs 1 h of support to close an episode.</summary>
    public static GateVerdict V(int i, string diagnosis, double confidence = 0.8) =>
        new(LoopId, Kind, diagnosis, confidence, "HIGH", M(i).AddHours(-4), M(i), (long)TimeSpan.FromHours(4).TotalMilliseconds,
            3600, 1, "3.0.0", "2.0.0", OpTravel: 10.0);   // CHG-422: the windows move the valve (a recovery needs it)

    public static long MsOf(DateTime t) => new DateTimeOffset(t).ToUnixTimeMilliseconds();

    public FakeEpisodeStore Store { get; } = new();
    public ListLogger Log { get; } = new();
    public Guid Run { get; } = Guid.NewGuid();
    public DateTimeOffset Clock { get; set; } = DateTimeOffset.Parse("2026-11-28T12:00Z");
    public EpisodeWriteGate Gate { get; }
    public LiveEpisodeFeed Live { get; }

    public EpisodeRig()
    {
        Gate = new EpisodeWriteGate(() => Clock);
        Live = new LiveEpisodeFeed(Store, Gate);
    }

    public BackfillEpisodeRebuilder Rebuilder(EpisodeWriteGate? gate = null) =>
        new(Store, gate ?? Gate, Log, EventFrameLifecycle.FamilyChangeWindows, clock: () => Clock);

    public async Task LiveAsync(int from, int to, string diagnosis, double confidence = 0.8)
    {
        for (var i = from; i <= to; i++) await Live.ApplyAsync(V(i, diagnosis, confidence));
    }

    public void Recalc(int from, int to, string diagnosis, double confidence = 0.8)
    {
        for (var i = from; i <= to; i++) Store.Recalculated(V(i, diagnosis, confidence), Run);
    }

    public BackfillEpisodeWork Work(int first, int last, string mode = "FILL_GAPS") =>
        new(BackfillGuid, mode, new[] { Run }, MsOf(M(first)), MsOf(M(last)));

    public IReadOnlyList<StoredEpisode> Episodes => Store.Episodes(LoopId, Kind);

    /// <summary>What the live service would have stored had it received every official row in window-end order.</summary>
    public IReadOnlyList<FrameState> Truth()
    {
        var fresh = new FakeEpisodeStore();
        foreach (var v in Store.Rows(LoopId, Kind)) fresh.ApplyLive(v, EventFrameLifecycle.FamilyChangeWindows);
        return fresh.Episodes(LoopId, Kind).Select(e => e.State).ToList();
    }

    /// <summary>Stiction from M0, the gap M4..M27 (6 h of "Not enough data": the episode shows unobservable), stiction again
    /// at M28..M29: one episode open across the gap. The backfill recalculated M4..M27.</summary>
    public static async Task<EpisodeRig> StoredAcrossTheGap()
    {
        var rig = new EpisodeRig();
        await rig.LiveAsync(0, 3, "CONFIRMED_STICTION");
        await rig.LiveAsync(4, 27, "INSUFFICIENT_DATA");
        await rig.LiveAsync(28, 29, "CONFIRMED_STICTION");
        rig.Episodes.Should().ContainSingle().Which.State.ClosedAt.Should().BeNull();
        return rig;
    }
}
