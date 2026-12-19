// Loop types Phase 4 (CHG-345): the structure the engine had for each loop over a past range, for a recalculation (data-gap
// backfill), a historical replay and an on-demand evaluation. The live engine keeps cplm.loop.structure (StructureEnvelope)
// on every sample; a bounded job has no envelope stream, so cplm-api reconstructs, per loop and period, the exact value the
// envelope carried then. Pure: the database read is StructureTimelineReader.
//
// Rules (the envelope's own, replayed):
//   * a structure is in force for the engine from max(valid_from, confirmed_at) to valid_to (null = open; a RETIRED one without
//     valid_to ends at retired_at): only structures that were CONFIRMED at some point (CONFIRMED, or RETIRED with confirmed_at);
//   * memberships, partners and their order exactly as StructureEnvelope.Group builds them; normalMode = the registry's
//     CURRENT normal_mode (there is no history of it: a documented limit);
//   * speedRatio (CASCADE only): the structure's pair records with computed_at_ms at or before the period start, published as
//     the store re-publishes them - a new value only when (state, value rounded to 0.1, reason) differs from the last one
//     published (CascadePairRules.Changed), carrying that record's values;
//   * settings (CHG-417): each membership gets its structure's valid known settings (StructureSettings.ForEnvelope: a CASCADE's
//     link transforms and levels, the Phase 5 settings) from the structure's CURRENT parameters (no history: a documented
//     limit, as normalMode); the loop's CURRENT declared measurement kind / operation class (CHG-415) and CURRENT required duty
//     (CHG-399, cpm.loop_registry.required_duty, R02 D10) ride the value too, as on the live envelope;
//   * a loop's periods are cut at every boundary (a structure starting or ending, a ratio publication), adjacent periods with
//     the same JSON are merged, and the periods cover the whole range (no membership = the registry normalMode, empty list).
// Listed: every run loop with a membership overlapping the range, and all members of those structures (the partners, which
// need their own structure on their copies). A loop with no membership in the range is not listed: the engine then uses the
// registry envelope as today, so a run of standalone loops gets no segment at all (its job arguments are unchanged).
using System.Text.Json;

namespace Traverse.CplmApi.Services.Structures;

/// <summary>One structure as stored (cpm.control_structure).</summary>
public sealed record TimelineStructure(Guid StructureId, string Kind, string Status, DateTime ValidFrom, DateTime? ValidTo,
    DateTime? ConfirmedAt, DateTime? RetiredAt, string? Parameters = null);

/// <summary>One member (cpm.control_structure_member); LoopId as registered.</summary>
public sealed record TimelineMember(Guid StructureId, string LoopId, string Role, string? OutputDrives);

/// <summary>One cascade pair record (analytics.cascade_response_pair) as the envelope would carry it.</summary>
public sealed record TimelinePairRecord(Guid StructureId, Guid PairRecordId, EnvelopeSpeedRatio Ratio);

/// <summary>[FromMs, ToMs) of one loop with the exact cplm.loop.structure value; ToMs null = to the end of the run.</summary>
public sealed record StructureSegment(string LoopId, long FromMs, long? ToMs, string Structure);

/// <summary>A partner that is not itself a run loop: what the job needs to read its samples (the --loops-b64 shape).</summary>
public sealed record ContextLoop(string LoopId, string Site, string LoopType, string IotDbDevice, int? GridSeconds, Guid? AssetUuid);

public static class StructureTimeline
{
    /// <summary>When the engine had the structure: [from, to) in ms (to null = open); null = never confirmed.</summary>
    public static (long From, long? To)? InForce(TimelineStructure s)
    {
        var everConfirmed = s.Status == StructureStatuses.Confirmed || (s.Status == StructureStatuses.Retired && s.ConfirmedAt is not null);
        if (!everConfirmed) return null;
        var from = Ms(s.ValidFrom);
        if (s.ConfirmedAt is { } c) from = Math.Max(from, Ms(c));
        var end = s.ValidTo ?? (s.Status == StructureStatuses.Retired ? s.RetiredAt : null);
        long? to = end is { } e ? Ms(e) : null;
        return to is { } t && t <= from ? null : (from, to);
    }

    private static bool Overlaps((long From, long? To) iv, long fromMs, long toMs) => iv.From < toMs && (iv.To is null || iv.To > fromMs);

    private static bool Covers((long From, long? To) iv, long at) => iv.From <= at && (iv.To is null || iv.To > at);

    /// <summary>The loops to list: every member of each structure in force over the range that has a run loop among its members.</summary>
    public static IReadOnlyList<string> ListedLoops(IEnumerable<string> runLoops, long fromMs, long toMs,
        IReadOnlyList<TimelineStructure> structures, IReadOnlyList<TimelineMember> members)
    {
        var run = new HashSet<string>(runLoops, StringComparer.OrdinalIgnoreCase);
        var overlapping = structures.Where(s => InForce(s) is { } iv && Overlaps(iv, fromMs, toMs)).Select(s => s.StructureId).ToHashSet();
        return members.Where(m => overlapping.Contains(m.StructureId)).GroupBy(m => m.StructureId)
            .Where(g => g.Any(m => run.Contains(m.LoopId)))
            .SelectMany(g => g.Select(m => m.LoopId))
            .Distinct(StringComparer.Ordinal).OrderBy(l => l, StringComparer.Ordinal).ToList();
    }

    /// <summary>The speed ratios the store published for a structure, oldest first (CascadePairStore's republish rule).</summary>
    public static IReadOnlyList<EnvelopeSpeedRatio> Publications(IEnumerable<TimelinePairRecord> records)
    {
        var published = new List<EnvelopeSpeedRatio>();
        CascadePairSummary? last = null;
        // the store's own order (computed_at_ms, then pair_record_id as Postgres sorts a uuid: its text form)
        foreach (var r in records.OrderBy(r => r.Ratio.AtMs).ThenBy(r => r.PairRecordId.ToString("D"), StringComparer.Ordinal))
        {
            var summary = new CascadePairSummary(r.Ratio.State, r.Ratio.Value, r.Ratio.Reason);
            if (!CascadePairRules.Changed(last, summary)) continue;
            published.Add(r.Ratio);
            last = summary;
        }
        return published;
    }

    /// <summary>The segments of every listed loop over [<paramref name="fromMs"/>, <paramref name="toMs"/>) (see the file header).</summary>
    public static IReadOnlyList<StructureSegment> Build(IEnumerable<string> runLoops, long fromMs, long toMs,
        IReadOnlyList<TimelineStructure> structures, IReadOnlyList<TimelineMember> members,
        IReadOnlyDictionary<string, string?> normalModes, IReadOnlyList<TimelinePairRecord> pairRecords,
        IReadOnlyDictionary<string, string?>? loopClasses = null, IReadOnlyDictionary<string, string?>? requiredDuties = null)
    {
        if (toMs <= fromMs) return Array.Empty<StructureSegment>();
        var listed = ListedLoops(runLoops, fromMs, toMs, structures, members);
        if (listed.Count == 0) return Array.Empty<StructureSegment>();
        var inForce = new Dictionary<Guid, (TimelineStructure S, (long From, long? To) Iv)>();
        foreach (var s in structures)
            if (InForce(s) is { } iv && Overlaps(iv, fromMs, toMs)) inForce[s.StructureId] = (s, iv);
        var membersOf = members.Where(m => inForce.ContainsKey(m.StructureId)).GroupBy(m => m.StructureId)
            .ToDictionary(g => g.Key, g => g.ToList());
        var ratios = pairRecords.GroupBy(r => r.StructureId).ToDictionary(g => g.Key, g => Publications(g));
        var modes = new Dictionary<string, string?>(normalModes, StringComparer.OrdinalIgnoreCase);

        var segments = new List<StructureSegment>();
        foreach (var loop in listed)
        {
            var own = inForce.Values.Where(x => membersOf.TryGetValue(x.S.StructureId, out var ms) && ms.Any(m => m.LoopId == loop)).ToList();
            var cuts = new SortedSet<long> { fromMs };
            foreach (var (s, iv) in own)
            {
                cuts.Add(iv.From);
                if (iv.To is { } to) cuts.Add(to);
                if (s.Kind == StructureEnvelope.CascadeKind && ratios.TryGetValue(s.StructureId, out var pubs))
                    foreach (var p in pubs) cuts.Add(p.AtMs);
            }
            var starts = cuts.Where(c => c >= fromMs && c < toMs).ToList();
            var mode = modes.GetValueOrDefault(loop);
            var loopClass = ValueOf(loopClasses, loop);
            var requiredDuty = ValueOf(requiredDuties, loop);                 // CHG-399: so a recalculated window has the duty verdict
            StructureSegment? open = null;
            for (var i = 0; i < starts.Count; i++)
            {
                var at = starts[i];
                var json = StructureEnvelope.StructureJson(mode, MembershipsAt(loop, at, own, membersOf, ratios), requiredDuty, loopClass);
                if (open is not null && open.Structure == json) continue;
                if (open is not null) segments.Add(open with { ToMs = at });
                open = new StructureSegment(loop, at, null, json);
            }
            if (open is not null) segments.Add(open);
        }
        return segments;
    }

    /// <summary>The value of a per-loop registry fact, the loop id matched ignoring case; null = none (or no dictionary).</summary>
    private static string? ValueOf(IReadOnlyDictionary<string, string?>? values, string loop)
    {
        if (values is null) return null;
        foreach (var (k, v) in values) if (string.Equals(k, loop, StringComparison.OrdinalIgnoreCase)) return v;
        return null;
    }

    /// <summary>The loop's memberships at one instant, as StructureEnvelope.ReadMembershipsAsync would have read them then.</summary>
    private static IReadOnlyList<StructureEnvelope.Membership> MembershipsAt(string loop, long at,
        IReadOnlyList<(TimelineStructure S, (long From, long? To) Iv)> own, IReadOnlyDictionary<Guid, List<TimelineMember>> membersOf,
        IReadOnlyDictionary<Guid, IReadOnlyList<EnvelopeSpeedRatio>> ratios)
    {
        var rows = new List<(string, Guid, string, string, string?, DateTime, string?, string?)>();
        foreach (var (s, iv) in own.Where(x => Covers(x.Iv, at)))
        {
            var all = membersOf[s.StructureId];
            foreach (var me in all.Where(m => m.LoopId == loop))
            {
                var others = all.Where(p => p.LoopId != me.LoopId).ToList();
                if (others.Count == 0) rows.Add((loop, s.StructureId, s.Kind, me.Role, me.OutputDrives, s.ValidFrom, null, null));
                foreach (var p in others) rows.Add((loop, s.StructureId, s.Kind, me.Role, me.OutputDrives, s.ValidFrom, p.LoopId, p.Role));
            }
        }
        var grouped = StructureEnvelope.Group(rows);
        if (!grouped.TryGetValue(loop, out var memberships)) return Array.Empty<StructureEnvelope.Membership>();
        var latest = new Dictionary<Guid, EnvelopeSpeedRatio>();
        foreach (var m in memberships)
            if (ratios.TryGetValue(m.StructureId, out var pubs) && pubs.LastOrDefault(p => p.AtMs <= at) is { } r) latest[m.StructureId] = r;
        var withRatios = StructureEnvelope.AttachSpeedRatios(grouped, latest);
        // CHG-417: the structures' settings, as the live envelope attaches them (a structure without valid known settings: unchanged)
        return StructureEnvelope.AttachSettings(withRatios, own.ToDictionary(x => x.S.StructureId, x => (x.S.Kind, x.S.Parameters)))[loop];
    }

    /// <summary>The partners that are not run loops (they get a context-loop entry so the job reads their samples).</summary>
    public static IReadOnlyList<string> ContextLoopIds(IEnumerable<StructureSegment> segments, IEnumerable<string> runLoops)
    {
        var run = new HashSet<string>(runLoops, StringComparer.OrdinalIgnoreCase);
        return segments.Select(s => s.LoopId).Where(l => !run.Contains(l)).Distinct(StringComparer.Ordinal).OrderBy(l => l, StringComparer.Ordinal).ToList();
    }

    /// <summary>The JSON array of segments: [{loop_id, from_ms, to_ms, structure}] (structure = the envelope value as a string).</summary>
    public static string SegmentsJson(IEnumerable<StructureSegment> segments) => JsonSerializer.Serialize(segments.Select(s => new
    {
        loop_id = s.LoopId, from_ms = s.FromMs, to_ms = s.ToMs, structure = s.Structure,
    }));

    /// <summary>The JSON array of context loops: [{loop_id, site, loop_type, iotdb_device, grid_seconds, asset_uuid}].</summary>
    public static string ContextLoopsJson(IEnumerable<ContextLoop> loops) => JsonSerializer.Serialize(loops.Select(l => new
    {
        loop_id = l.LoopId, site = l.Site, loop_type = l.LoopType, iotdb_device = l.IotDbDevice, grid_seconds = l.GridSeconds,
        asset_uuid = l.AssetUuid?.ToString(),
    }));

    private static long Ms(DateTime t) => new DateTimeOffset(t.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(t, DateTimeKind.Utc) : t.ToUniversalTime())
        .ToUnixTimeMilliseconds();
}
