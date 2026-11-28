namespace Traverse.CplmApi.Services.Backfill;

// CHG-235 (data-gap backfill, Tasks 4.1 / 4.1b) - the pure part of the episode rebuild: the values it works on, the replay
// through the live lifecycle, and the plan that maps the replayed episodes onto the stored ones (FILL_GAPS / RECALCULATE_ALL).

/// <summary>A stored episode (analytics.cplm_event_frames). <see cref="HasActions"/>: acknowledged, shelved, a note, an action
/// row (cplm_event_actions) or a linked loop note (investigation_reference.event_id); <see cref="LastActionAt"/> = the newest
/// dated one of them (null when none is dated).</summary>
public sealed record StoredEpisode(long Id, FrameState State, string? CalculationVersion, string? DynamicsProfileVersion,
    bool HasActions = false, DateTime? LastActionAt = null);

/// <summary>An episode of the replayed timeline, with the versions of the verdict that opened it (as the live insert stores them).</summary>
public sealed record ReplayedEpisode(FrameState State, string? CalculationVersion, string? DynamicsProfileVersion);

/// <summary>One official gate-result row: its verdict, and whether the live service received it (a LIVE payload; a
/// recalculated row's payload says BACKFILL, so the live service never saw it).</summary>
public sealed record EpisodeVerdictRow(GateVerdict Verdict, bool Live);

/// <summary>A stored episode that takes the replayed state (its id, and so its user actions, stay).</summary>
public sealed record EpisodeUpdate(long Id, StoredEpisode Before, ReplayedEpisode Target);

public enum EpisodeWriteKind { Delete, Update, Insert }

/// <summary>One write of a plan: a delete or an update names the stored id; an update or an insert carries the new state.</summary>
public sealed record EpisodeWrite(EpisodeWriteKind Kind, long Id, ReplayedEpisode? Target);

/// <summary>
/// The writes for one loop and window kind (one transaction), or why nothing is written (<see cref="Refused"/>).
/// Counts: <see cref="Created"/> = new rows (a new episode, or a part cut off by a split); <see cref="Closed"/> = stored
/// episodes whose close the rebuild set or moved; <see cref="Extended"/> = the other stored episodes it changed (a re-opened
/// one included). RECALCULATE_ALL only (Task 4.1b): <see cref="Deleted"/> = episodes without user actions removed;
/// <see cref="KeptUserActions"/> = episodes with user actions the results no longer support, kept (an open one closed and
/// marked; a closed one unchanged).
/// </summary>
public sealed record BackfillEpisodePlan(IReadOnlyList<EpisodeUpdate> Updates, IReadOnlyList<ReplayedEpisode> Inserts,
    IReadOnlyList<string> Notes, string? Refused = null)
{
    /// <summary>RECALCULATE_ALL: stored episodes without user actions that no replayed episode takes over.</summary>
    public IReadOnlyList<StoredEpisode> Deletes { get; init; } = Array.Empty<StoredEpisode>();
    /// <summary>RECALCULATE_ALL: every stored episode with user actions that no replayed episode takes over. Its target is the
    /// closed, marked state when it was open, else its stored state unchanged (nothing written for it).</summary>
    public IReadOnlyList<EpisodeUpdate> Kept { get; init; } = Array.Empty<EpisodeUpdate>();

    public bool HasWrites => Updates.Count > 0 || Inserts.Count > 0 || Deletes.Count > 0 || KeptWrites.Any();
    public int Created => Inserts.Count;
    public int Closed => Updates.Count(u => u.Target.State.ClosedAt is not null && u.Target.State.ClosedAt != u.Before.State.ClosedAt);
    public int Extended => Updates.Count - Closed;
    public int Deleted => Deletes.Count;
    public int KeptUserActions => Kept.Count;

    /// <summary>The order one transaction applies them in: deletes, closing updates (the kept episodes among them), the other
    /// updates, then the inserts, closed ones first - so two episodes of one family are never open at once
    /// (uq_cplm_event_frames_open).</summary>
    public IEnumerable<EpisodeWrite> Writes()
    {
        foreach (var d in Deletes) yield return new EpisodeWrite(EpisodeWriteKind.Delete, d.Id, null);
        foreach (var u in KeptWrites.Concat(Updates).OrderBy(u => u.Target.State.ClosedAt is null))
            yield return new EpisodeWrite(EpisodeWriteKind.Update, u.Id, u.Target);
        foreach (var e in Inserts.OrderBy(e => e.State.ClosedAt is null))
            yield return new EpisodeWrite(EpisodeWriteKind.Insert, 0, e);
    }

    /// <summary>The kept episodes whose row changes (an open one closed and marked).</summary>
    private IEnumerable<EpisodeUpdate> KeptWrites => Kept.Where(u => u.Target.State != u.Before.State);

    public static BackfillEpisodePlan Refuse(string why) =>
        new(Array.Empty<EpisodeUpdate>(), Array.Empty<ReplayedEpisode>(), Array.Empty<string>(), why);
}

/// <summary>
/// How the episodes of a recalculated range are rebuilt. Steps 1 and 2's seed check and scope hold in both modes; the mapping
/// below is FILL_GAPS. RECALCULATE_ALL (Task 4.1b, the default since 28 Nov) maps differently: merges, deletes of episodes
/// without user actions, and episodes with user actions kept when unsupported - an open one closed and marked
/// (<see cref="RecalculateAll"/>).
///   1. Replay: the official rows (newest LIVE / flink row per window end) go, in window-end order, through
///      <see cref="EventFrameLifecycle.Apply"/> - the live rules, not a copy - starting at <see cref="SeedFrom"/>.
///   2. Plan: the episode open when the first recalculated window began must replay exactly (same family, same opening),
///      else nothing is written. Episodes closed before that window are left alone (their windows did not change). In
///      scope: the episodes in the range [first mark - 24 h, last mark], and, transitively, every episode overlapping one in
///      scope (the continuation of an episode the range changed). Each stored episode in scope must have a replayed
///      counterpart (same family, overlapping): one = extended (or closed at the right window); several = split; none = it
///      would be deleted, so the loop and kind are left as they are. A replayed episode spanning two stored ones (a merge) is
///      refused too. Replayed episodes without a stored counterpart are new.
///   3. Split: the part that keeps the id is the one holding the user actions - the last part opened at or before the newest
///      action - else the first part; the other parts are new rows.
/// </summary>
public static class BackfillEpisodePlanner
{
    /// <summary>CHG-235 (Task 4.1b): the close_reason written on an episode kept only for its user actions that was still open
    /// and is closed by the rebuild (VARCHAR(32), no schema change; the episode views read it as "Closed · not supported by
    /// recalculation"). A kept episode already closed keeps its own close_reason.</summary>
    public const string NotSupportedReason = "NOT_SUPPORTED_BY_RECALCULATION";
    /// <summary>What the log says about such an episode.</summary>
    public const string KeptNote = "kept: has user actions, not supported by recalculated results";

    /// <summary>
    /// Where the replay starts: the opening of the episode open when the first recalculated window ends (every earlier window
    /// is unchanged, so replaying from its opening rebuilds its state exactly), else that first recalculated window.
    /// </summary>
    public static DateTime SeedFrom(IReadOnlyList<StoredEpisode> stored, DateTime firstRecalculated) =>
        stored.Where(e => OpenAt(e.State, firstRecalculated)).Select(e => e.State.OpenedAt).DefaultIfEmpty(firstRecalculated).Min();

    /// <summary>The live service's write step for one verdict (CplmEventFrameService.ApplyVerdictAsync: open, close and open,
    /// close, or update the open episode), applied to an in-memory timeline.</summary>
    public static IReadOnlyList<ReplayedEpisode> Replay(IEnumerable<GateVerdict> verdicts, int familyChangeWindows)
    {
        var episodes = new List<ReplayedEpisode>();
        var open = -1;
        foreach (var v in verdicts)
        {
            var t = EventFrameLifecycle.Apply(open >= 0 ? episodes[open].State : null, v, familyChangeWindows);
            switch (t.Kind)
            {
                case TransitionKind.Ignore:
                    break;
                case TransitionKind.Open:
                    episodes.Add(new ReplayedEpisode(t.Frame!, v.CalculationVersion, v.DynamicsProfileVersion));
                    open = episodes.Count - 1;
                    break;
                case TransitionKind.CloseAndOpen:
                    episodes[open] = episodes[open] with { State = t.Closed! };
                    episodes.Add(new ReplayedEpisode(t.Frame!, v.CalculationVersion, v.DynamicsProfileVersion));
                    open = episodes.Count - 1;
                    break;
                case TransitionKind.Close:
                    episodes[open] = episodes[open] with { State = t.Frame! };
                    open = -1;
                    break;
                default:
                    episodes[open] = episodes[open] with { State = t.Frame! };
                    break;
            }
        }
        return episodes;
    }

    /// <summary>
    /// The rows hold exactly what the live service has applied for this loop and kind, so the rebuilt episodes can take over
    /// from it without losing or repeating a live verdict:
    ///   live position known  - no LIVE row newer than it (the result consumer is not ahead: that verdict would be applied
    ///                          twice), and a row at it, unless it lies before the replay (the result consumer is not behind:
    ///                          that verdict would be lost);
    ///   not known yet        - the gate has settled and no LIVE row is newer than the process start (nothing flows).
    /// </summary>
    public static bool InStepWithLive(LiveEpisodePosition live, IReadOnlyList<EpisodeVerdictRow> rows, DateTime seed)
    {
        if (live.LatestApplied is not { } applied)
            return live.Settled && !rows.Any(r => r.Live && r.Verdict.WindowEnd >= live.Since);
        if (rows.Any(r => r.Live && r.Verdict.WindowEnd > applied)) return false;
        return applied < seed || rows.Any(r => r.Verdict.WindowEnd == applied);
    }

    /// <param name="recalculateAll">The run's mode is RECALCULATE_ALL (<see cref="RecalculateAll"/>), else FILL_GAPS.</param>
    public static BackfillEpisodePlan Plan(IReadOnlyList<StoredEpisode> stored, IReadOnlyList<ReplayedEpisode> replayed,
        DateTime firstRecalculated, DateTime rangeStart, DateTime lastMark, bool recalculateAll = false)
    {
        var g = firstRecalculated;
        var storedOpen = stored.Where(e => OpenAt(e.State, g)).ToList();
        var replayedOpen = replayed.Where(r => OpenAt(r.State, g)).ToList();
        if (storedOpen.Count > 1)
            return BackfillEpisodePlan.Refuse($"episodes {Ids(storedOpen)} were all open when the first recalculated window began");
        if (storedOpen.Count == 1 && (replayedOpen.Count != 1 || !SameOpening(storedOpen[0].State, replayedOpen[0].State)))
            return BackfillEpisodePlan.Refuse($"episode {storedOpen[0].Id} (opened {storedOpen[0].State.OpenedAt:o}) cannot be replayed from the kept results");
        if (storedOpen.Count == 0 && replayedOpen.Count > 0)
            return BackfillEpisodePlan.Refuse("the windows before the first recalculated one replay to an episode that is not stored");

        var s = stored.Where(e => Reaches(e.State, g)).ToList();
        var r = replayed.Where(x => Reaches(x.State, g)).ToList();
        var (inS, inR) = Scope(s, r, rangeStart, lastMark);
        return recalculateAll ? RecalculateAll(s, r, inS, inR) : FillGaps(s, r, inS, inR);
    }

    /// <summary>FILL_GAPS (Task 4.1): extend or split only - a merge, or a stored episode without a counterpart, leaves the
    /// loop and kind as they are.</summary>
    private static BackfillEpisodePlan FillGaps(List<StoredEpisode> s, List<ReplayedEpisode> r, bool[] inS, bool[] inR)
    {
        var parts = new Dictionary<int, List<int>>();
        var inserts = new List<ReplayedEpisode>();
        for (var j = 0; j < r.Count; j++)
        {
            if (!inR[j]) continue;
            var owners = Enumerable.Range(0, s.Count).Where(i => inS[i] && Corresponds(s[i].State, r[j].State)).ToList();
            if (owners.Count > 1)
                return BackfillEpisodePlan.Refuse($"the recalculated results would merge episodes {Ids(owners.Select(i => s[i]))}");
            if (owners.Count == 0) { inserts.Add(r[j]); continue; }
            if (!parts.TryGetValue(owners[0], out var list)) parts[owners[0]] = list = new List<int>();
            list.Add(j);
        }
        for (var i = 0; i < s.Count; i++)
            if (inS[i] && !parts.ContainsKey(i))
                return BackfillEpisodePlan.Refuse($"episode {s[i].Id} ({s[i].State.Family}, opened {s[i].State.OpenedAt:o}) has no counterpart in the recalculated timeline and is never deleted");

        var updates = new List<EpisodeUpdate>();
        var notes = new List<string>();
        foreach (var (i, js) in parts.OrderBy(p => p.Key))
        {
            var pieces = js.Select(j => r[j]).OrderBy(p => p.State.OpenedAt).ToList();
            var keep = KeeperIndex(s[i], pieces);
            if (s[i].State != pieces[keep].State) updates.Add(new EpisodeUpdate(s[i].Id, s[i], pieces[keep]));
            inserts.AddRange(pieces.Where((_, k) => k != keep));
            if (pieces.Count > 1) notes.Add(SplitNote(s[i], pieces[keep], pieces.Count - 1));
        }
        return new BackfillEpisodePlan(updates, inserts, notes);
    }

    /// <summary>
    /// RECALCULATE_ALL (Task 4.1b, CHG-235): each replayed episode in scope becomes one row. The stored episodes take them over -
    /// first those with user actions, the newest action first, each on its keeper part among the parts still free (the id
    /// stays with the part holding the newest user action, also in a merge); then the others, oldest first, each on its first
    /// free part. A replayed episode no stored one takes is new. A stored episode left without a part is deleted when it has
    /// no user actions (merged into another, or not supported at all); with user actions it is never deleted but kept: when
    /// still open, closed at the end of its support and marked <see cref="NotSupportedReason"/>; when already closed, left
    /// exactly as it is. Every kept episode is counted and logged; only rows whose state changes are written.
    /// </summary>
    private static BackfillEpisodePlan RecalculateAll(List<StoredEpisode> s, List<ReplayedEpisode> r, bool[] inS, bool[] inR)
    {
        var owner = new int?[r.Count];
        var part = new Dictionary<int, int>();
        var order = Enumerable.Range(0, s.Count).Where(i => inS[i])
            .OrderBy(i => s[i].HasActions ? 0 : 1)
            .ThenByDescending(i => s[i].HasActions ? s[i].LastActionAt ?? DateTime.MinValue : DateTime.MinValue)
            .ThenBy(i => s[i].State.OpenedAt).ThenBy(i => s[i].Id);
        foreach (var i in order)
        {
            var free = Enumerable.Range(0, r.Count).Where(j => inR[j] && owner[j] is null && Corresponds(s[i].State, r[j].State))
                .OrderBy(j => r[j].State.OpenedAt).ToList();
            if (free.Count == 0) continue;
            var j = free[KeeperIndex(s[i], free.Select(x => r[x]).ToList())];
            owner[j] = i;
            part[i] = j;
        }

        var inserts = Enumerable.Range(0, r.Count).Where(j => inR[j] && owner[j] is null).Select(j => r[j]).ToList();
        var updates = new List<EpisodeUpdate>();
        var kept = new List<EpisodeUpdate>();
        var deletes = new List<StoredEpisode>();
        var notes = new List<string>();
        for (var i = 0; i < s.Count; i++)
        {
            if (!inS[i]) continue;
            if (part.TryGetValue(i, out var j))
            {
                if (s[i].State != r[j].State) updates.Add(new EpisodeUpdate(s[i].Id, s[i], r[j]));
                var cut = inserts.Count(x => Corresponds(s[i].State, x.State));
                if (cut > 0) notes.Add(SplitNote(s[i], r[j], cut));
                continue;
            }
            var into = Enumerable.Range(0, r.Count).FirstOrDefault(x => owner[x] is not null && Corresponds(s[i].State, r[x].State), -1);
            var why = into < 0 ? "is not supported by the recalculated results" : $"was merged into episode {s[owner[into]!.Value].Id} by the recalculated results";
            if (!s[i].HasActions)
            {
                deletes.Add(s[i]);
                notes.Add($"episode {s[i].Id} ({s[i].State.Family}, opened {s[i].State.OpenedAt:o}) {why} and has no user actions: removed");
                continue;
            }
            // controller ruling (28 Nov): only an episode still open is closed and marked; one already closed is left exactly as
            // it is (its own close_reason stays) - its "not supported" mark goes to the log and the count only
            var stays = new ReplayedEpisode(s[i].State, s[i].CalculationVersion, s[i].DynamicsProfileVersion);
            kept.Add(new EpisodeUpdate(s[i].Id, s[i], s[i].State.ClosedAt is null ? Keep(s[i]) : stays));
            if (into >= 0) notes.Add($"episode {s[i].Id} ({s[i].State.Family}, opened {s[i].State.OpenedAt:o}) {why}; it has user actions, so it is kept");
        }
        return new BackfillEpisodePlan(updates, inserts, notes) { Deletes = deletes, Kept = kept };
    }

    /// <summary>An open episode kept only for its user actions: everything as stored, closed at the end of its support (live
    /// would otherwise go on extending an episode the results do not support), and marked. Never applied to a closed one.</summary>
    private static ReplayedEpisode Keep(StoredEpisode e) => new(e.State with
    {
        ClosedAt = e.State.SupportUntil ?? e.State.OpenedAt,
        ConditionState = "CLOSED",
        CloseReason = NotSupportedReason,
        CandidateFamily = null,
        CandidateWindows = 0,
    }, e.CalculationVersion, e.DynamicsProfileVersion);

    private static string SplitNote(StoredEpisode e, ReplayedEpisode keep, int newParts) => e.HasActions
        ? $"episode {e.Id} carries user actions and was split by the recalculated results: the part opened {keep.State.OpenedAt:o} keeps the id and its actions; {newParts} new episode(s)"
        : $"episode {e.Id} was split by the recalculated results into {newParts + 1} episodes; it keeps the part opened {keep.State.OpenedAt:o}";

    /// <summary>In scope: the episodes in [rangeStart, lastMark], then every episode overlapping one in scope, until none is added.</summary>
    private static (bool[] Stored, bool[] Replayed) Scope(List<StoredEpisode> s, List<ReplayedEpisode> r, DateTime rangeStart, DateTime lastMark)
    {
        var inS = s.Select(e => Intersects(e.State, rangeStart, lastMark)).ToArray();
        var inR = r.Select(x => Intersects(x.State, rangeStart, lastMark)).ToArray();
        for (var grew = true; grew;)
        {
            grew = false;
            for (var i = 0; i < s.Count; i++)
                if (!inS[i] && r.Where((_, j) => inR[j]).Any(x => Overlaps(x.State, s[i].State))) inS[i] = grew = true;
            for (var j = 0; j < r.Count; j++)
                if (!inR[j] && s.Where((_, i) => inS[i]).Any(e => Overlaps(e.State, r[j].State))) inR[j] = grew = true;
        }
        return (inS, inR);
    }

    /// <summary>The part holding the user actions keeps the id: the last part opened at or before the newest action. Without
    /// actions (or without a dated one) the first part keeps it - the episode keeps its opening.</summary>
    private static int KeeperIndex(StoredEpisode stored, IReadOnlyList<ReplayedEpisode> pieces)
    {
        if (!stored.HasActions || stored.LastActionAt is not { } at) return 0;
        var keep = 0;
        for (var k = 0; k < pieces.Count; k++)
            if (pieces[k].State.OpenedAt <= at) keep = k;
        return keep;
    }

    private static bool OpenAt(FrameState f, DateTime t) => f.OpenedAt < t && (f.ClosedAt is null || f.ClosedAt >= t);
    private static bool Reaches(FrameState f, DateTime t) => f.ClosedAt is null || f.ClosedAt >= t;
    private static bool Intersects(FrameState f, DateTime from, DateTime to) => f.OpenedAt <= to && End(f) >= from;
    private static bool Overlaps(FrameState a, FrameState b) => a.OpenedAt <= End(b) && b.OpenedAt <= End(a);
    private static bool Corresponds(FrameState a, FrameState b) => a.Family == b.Family && Overlaps(a, b);
    private static bool SameOpening(FrameState a, FrameState b) => a.Family == b.Family && a.OpenedAt == b.OpenedAt;
    private static DateTime End(FrameState f) => f.ClosedAt ?? DateTime.MaxValue;
    private static string Ids(IEnumerable<StoredEpisode> episodes) => string.Join(", ", episodes.Select(e => e.Id));
}
