namespace Traverse.CplmApi.Services.Instruments;

/// <summary>One row of cpm.instrument_health_mode_history (mode_to null = a unit override cleared).</summary>
public sealed record HealthModeChange(
    long Id, string ScopeKind, string ScopeKey, string? ModeFrom, string? ModeTo, string ChangedBy, DateTime ChangedAt, string? Note,
    bool AcknowledgedShortWatch);

/// <summary>One step of a loop's effective health-mode timeline: the mode in force from <see cref="FromMs"/> to the next step.</summary>
public sealed record HealthModeStep(string Mode, long FromMs);

/// <summary>
/// CHG-304 (loop types H2, watch-only switch): the pure rules. Instrument health first runs in WATCH (the engine computes what
/// health would change and reports it, nothing is applied); ENFORCE applies it. The mode is set for the whole site and may be
/// overridden per unit (loop_registry.unit). No row = WATCH. Switching to ENFORCE needs 14 days of watching, unless the person
/// confirms a shorter watch (recorded in the history).
/// </summary>
public static class HealthModeRules
{
    public const string Watch = "WATCH";
    public const string Enforce = "ENFORCE";
    public const string Site = "SITE";
    public const string Unit = "UNIT";
    public const string SiteKey = "*";
    public const int MaxTimelineSteps = 50;
    public static readonly TimeSpan MinWatch = TimeSpan.FromDays(14);

    public static bool IsMode(string? m) => m is Watch or Enforce;

    /// <summary>The effective mode: the unit's override when there is one, else the site's, else WATCH.</summary>
    public static string Effective(string? siteMode, string? unitOverride) =>
        IsMode(unitOverride) ? unitOverride! : IsMode(siteMode) ? siteMode! : Watch;

    /// <summary>
    /// A unit's effective timeline from the site and unit history (other units' rows are ignored; a null unit follows the site
    /// only). Ascending; the first step is from 0 with the mode before the first change (WATCH unless the first row says
    /// otherwise); only changes of the EFFECTIVE mode make a step; at most the last <see cref="MaxTimelineSteps"/> steps.
    /// </summary>
    public static IReadOnlyList<HealthModeStep> Timeline(string? unit, IEnumerable<HealthModeChange> history)
    {
        var rows = history
            .Where(h => h.ScopeKind == Site || (h.ScopeKind == Unit && unit is not null && string.Equals(h.ScopeKey, unit, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(h => h.ChangedAt).ThenBy(h => h.Id).ToList();
        var firstSite = rows.FirstOrDefault(h => h.ScopeKind == Site);
        var firstUnit = rows.FirstOrDefault(h => h.ScopeKind == Unit);
        string? site = firstSite?.ModeFrom;
        string? over = firstUnit?.ModeFrom;
        var steps = new List<HealthModeStep> { new(Effective(site, over), 0) };
        foreach (var h in rows)
        {
            if (h.ScopeKind == Site) site = h.ModeTo;
            else over = h.ModeTo;
            var mode = Effective(site, over);
            if (mode == steps[^1].Mode) continue;
            var at = Ms(h.ChangedAt);
            if (steps.Count > 1 && steps[^1].FromMs == at) steps.RemoveAt(steps.Count - 1);   // two changes in one millisecond
            if (steps.Count > 0 && steps[^1].Mode == mode) continue;
            steps.Add(new HealthModeStep(mode, at));
        }
        return steps.Count <= MaxTimelineSteps ? steps : steps.Skip(steps.Count - MaxTimelineSteps).ToList();
    }

    /// <summary>The mode in force at <paramref name="at"/> on a timeline (WATCH before the first step).</summary>
    public static string ModeAt(IReadOnlyList<HealthModeStep> timeline, DateTime at)
    {
        var ms = Ms(at);
        var mode = Watch;
        foreach (var s in timeline)
        {
            if (s.FromMs > ms) break;
            mode = s.Mode;
        }
        return mode;
    }

    /// <summary>
    /// The 14-day guard for a switch to ENFORCE. <paramref name="watchedSince"/> = when watching began for the scope: the
    /// earliest open link of its loops (null = nothing linked, nothing watched). Returns null when allowed, else the sentence the
    /// screen shows.
    /// </summary>
    public static string? EnforceRefusal(string scopeName, DateTime? watchedSince, DateTime now, bool acknowledgedShortWatch)
    {
        if (acknowledgedShortWatch) return null;
        if (watchedSince is null)
            return $"{scopeName} has no linked device yet, so nothing has been watched. Link devices and watch for 14 days first, "
                   + "or confirm that you accept switching on without watching.";
        var watched = now - watchedSince.Value;
        if (watched >= MinWatch) return null;
        var days = Math.Max(0, (int)Math.Floor(watched.TotalDays));
        var ready = watchedSince.Value + MinWatch;
        return $"{scopeName} has been watched for {days} day{(days == 1 ? "" : "s")}. Health can be switched on after 14 days "
               + $"(from {ready:yyyy-MM-dd HH:mm} UTC), or confirm that you accept a shorter watch.";
    }

    /// <summary>Whole days watched (null when nothing is linked).</summary>
    public static int? WatchDays(DateTime? watchedSince, DateTime now) =>
        watchedSince is null ? null : Math.Max(0, (int)Math.Floor((now - watchedSince.Value).TotalDays));

    public static long Ms(DateTime t) => new DateTimeOffset(Utc(t)).ToUnixTimeMilliseconds();

    public static DateTime Utc(DateTime t) => t.Kind switch
    {
        DateTimeKind.Utc => t,
        DateTimeKind.Local => t.ToUniversalTime(),
        _ => DateTime.SpecifyKind(t, DateTimeKind.Utc),
    };
}
