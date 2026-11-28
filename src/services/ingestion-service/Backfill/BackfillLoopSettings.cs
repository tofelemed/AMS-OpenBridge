using Traverse.IngestionService.Backfill.Gaps;
using Traverse.IngestionService.Models;
using Traverse.IngestionService.Pipeline;
using Traverse.IngestionService.Services;

namespace Traverse.IngestionService.Backfill;

/// <summary>CHG-228 Task 1.2e: the joiner settings one loop replays with, and where they came from (for the run log).</summary>
public sealed record LoopReplaySettings(LoopIngestSettings Settings, string Origin);

/// <summary>Loops of one run that replay on the same grid for the same reason (one run-log line each).</summary>
public sealed record LoopGridGroup(int GridSeconds, string Origin, IReadOnlyList<string> LoopIds)
{
    /// <summary>No live source feeds these loops: their grid is a fallback, not the one live joins them on.</summary>
    public bool Fallback => Origin.StartsWith(BackfillLoopSettings.NoLiveSource, StringComparison.Ordinal);
}

/// <summary>CHG-228 Task 1.2e: the settings of each loop a live source feeds, and the fallback for every other loop.</summary>
public sealed record LoopSettingsPlan
{
    public LoopSettingsPlan(LoopIngestSettings fallback, string fallbackOrigin,
        IReadOnlyDictionary<string, LoopReplaySettings> perLoop)
    {
        Fallback = fallback;
        FallbackOrigin = fallbackOrigin;
        PerLoop = new Dictionary<string, LoopReplaySettings>(perLoop, StringComparer.OrdinalIgnoreCase);
    }

    public LoopIngestSettings Fallback { get; }
    public string FallbackOrigin { get; }
    /// <summary>Keyed by loop id, case-insensitive (as the registry resolves loop tags).</summary>
    public IReadOnlyDictionary<string, LoopReplaySettings> PerLoop { get; }

    public LoopReplaySettings For(string loopId) =>
        PerLoop.TryGetValue(loopId, out var s) ? s : new LoopReplaySettings(Fallback, FallbackOrigin);

    /// <summary>The same settings for every loop.</summary>
    public static LoopSettingsPlan Uniform(LoopIngestSettings settings, string origin) =>
        new(settings, origin, new Dictionary<string, LoopReplaySettings>());

    /// <summary>The plan with one change applied to every loop's settings and to the fallback.</summary>
    public LoopSettingsPlan Select(Func<LoopIngestSettings, LoopIngestSettings> change) =>
        new(change(Fallback), FallbackOrigin,
            PerLoop.ToDictionary(kv => kv.Key, kv => kv.Value with { Settings = change(kv.Value.Settings) }));
}

/// <summary>
/// CHG-228 Task 1.2e: live joins each loop at the grid of the MQTT source that feeds it, so a backfill replays each loop
/// on that grid too. The source that feeds a loop is the one whose subscriber joined it: its ingestion.loop_state rows
/// (config_id = the live source; the same map the automatic backfill uses). Only active sources that actually run
/// count, so a parked duplicate feed (CHG-062) never does. When several hold a loop, the one with the largest
/// last_emitted_ts_ms feeds it now (a source the loop left keeps its row, but its time stops); a tie goes to the oldest.
/// Controller ruling (fix round 1, I1): ONLY the grid comes from that live source. Everything else (parameter names,
/// MODE codes, quality protocol) is the fallback's, exactly as before this task, so the OT history is read and joined
/// with one set of names. The fallback is the history source's own loop_ingest, else the oldest active live source's,
/// else the defaults; a loop no live source feeds replays with it in full, grid included.
/// </summary>
public static class BackfillLoopSettings
{
    public const string NoLiveSource = "no live source feeds this loop";
    private const int LoopsPerLogLine = 20;

    /// <summary>Reads each live source's loop state (one query per live source), then <see cref="Resolve"/>.</summary>
    public static async Task<LoopSettingsPlan> ResolveAsync(ProfileConfig history, IReadOnlyList<DataSourceRow> activeSources,
        ILoopFeedState loopState, CancellationToken ct)
    {
        var feeds = new List<(DataSourceRow, IReadOnlyDictionary<string, long>)>();
        foreach (var live in LiveFeeds(activeSources))
            feeds.Add((live, await loopState.LastEmittedAsync(live.ConfigId, ct)));
        return Resolve(history, activeSources, feeds);
    }

    /// <summary>The live loop sources whose subscribers run: active MQTT_LOOP_SAMPLES rows that are not a parked
    /// duplicate feed, oldest first (the subscriber manager's rule).</summary>
    public static IReadOnlyList<DataSourceRow> LiveFeeds(IEnumerable<DataSourceRow> activeSources)
    {
        var rows = activeSources.Where(r => r.IsActive && LoopSourceConflicts.IsLoop(r)).ToList();
        var losers = LoopSourceConflicts.ResolveLosers(rows);
        return LoopSourceConflicts.Order(rows.Where(r => !losers.ContainsKey(r.ConfigId))).ToList();
    }

    /// <param name="feeds">Each live source (from <see cref="LiveFeeds"/>) with the loops its loop state holds and their
    /// last_emitted_ts_ms.</param>
    public static LoopSettingsPlan Resolve(ProfileConfig history, IEnumerable<DataSourceRow> activeSources,
        IEnumerable<(DataSourceRow Source, IReadOnlyDictionary<string, long> LastEmitted)> feeds)
    {
        // The fallback is (own ?? oldest live ?? defaults): the "(own ?? fallback)" of the ruling.
        var (fallback, fallbackOrigin) = Fallback(history, activeSources);
        var chosen = new Dictionary<string, (int Grid, string Name, long LastEmitted, int Feeders)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (source, lastEmitted) in feeds.OrderBy(f => f.Source.CreatedAt).ThenBy(f => f.Source.ConfigId))
        {
            // The grid the subscriber of that source joins on (OtIngestionHostService.StartOneAsync).
            var grid = (ProfileConfig.FromJson(source.ProfileConfig).LoopIngest ?? new LoopIngestConfig()).Resolve().GridSeconds;
            foreach (var (loopId, ts) in lastEmitted)
            {
                if (!chosen.TryGetValue(loopId, out var best)) { chosen[loopId] = (grid, source.Name, ts, 1); continue; }
                // Oldest first, so only a strictly newer last emission takes the loop over.
                chosen[loopId] = ts > best.LastEmitted
                    ? (grid, source.Name, ts, best.Feeders + 1)
                    : (best.Grid, best.Name, best.LastEmitted, best.Feeders + 1);
            }
        }
        var perLoop = chosen.ToDictionary(kv => kv.Key, kv => new LoopReplaySettings(
            fallback with { GridSeconds = kv.Value.Grid },
            kv.Value.Feeders == 1
                ? $"live source '{kv.Value.Name}'"
                : $"live source '{kv.Value.Name}' (newest data of {kv.Value.Feeders} live sources holding this loop)"),
            StringComparer.OrdinalIgnoreCase);
        return new LoopSettingsPlan(fallback, fallbackOrigin, perLoop);
    }

    /// <summary>The settings of a loop no live source feeds: the history source's own loop_ingest, else the oldest active
    /// live loop source's (its grid, roles, mode vocabulary and quality protocol), else the defaults.</summary>
    public static (LoopIngestSettings Settings, string Origin) Fallback(ProfileConfig history, IEnumerable<DataSourceRow> activeSources)
    {
        if (history.LoopIngest is { } own) return (own.Resolve(), $"{NoLiveSource}: the history source's own settings");
        var oldest = activeSources
            .Where(r => r.IsActive && r.ProfileType == LoopSourceConflicts.LoopProfile)
            .OrderBy(r => r.CreatedAt)
            .Select(r => (Row: r, LoopIngest: ProfileConfig.FromJson(r.ProfileConfig).LoopIngest))
            .FirstOrDefault(x => x.LoopIngest is not null);
        return oldest.LoopIngest is { } li
            ? (li.Resolve(), $"{NoLiveSource}: the oldest live source '{oldest.Row.Name}'")
            : (new LoopIngestConfig().Resolve(), $"{NoLiveSource}: the defaults");
    }

    /// <summary>The run's loops grouped by grid and origin, in first-seen order, for the run log.</summary>
    public static IReadOnlyList<LoopGridGroup> Groups(BackfillSource source, IEnumerable<RegistryLoop> loops) =>
        loops.Select(l => (l.LoopId, Choice: source.For(l.LoopId)))
            .GroupBy(x => (x.Choice.Settings.GridSeconds, x.Choice.Origin))
            .Select(g => new LoopGridGroup(g.Key.GridSeconds, g.Key.Origin, g.Select(x => x.LoopId).ToList()))
            .ToList();

    /// <summary>One run-log line per group: the grid, why, and the loops (the first 20, then a count).</summary>
    public static void Log(ILogger log, Guid backfillId, BackfillSource source, IEnumerable<RegistryLoop> loops)
    {
        foreach (var g in Groups(source, loops))
        {
            var names = string.Join(", ", g.LoopIds.Take(LoopsPerLogLine))
                        + (g.LoopIds.Count > LoopsPerLogLine ? $" and {g.LoopIds.Count - LoopsPerLogLine} more" : "");
            log.Log(g.Fallback ? LogLevel.Warning : LogLevel.Information,
                "Backfill {Id}: {Count} loop(s) replay on the {Grid} s grid ({Origin}): {Loops}",
                backfillId, g.LoopIds.Count, g.GridSeconds, g.Origin, names);
        }
    }
}
