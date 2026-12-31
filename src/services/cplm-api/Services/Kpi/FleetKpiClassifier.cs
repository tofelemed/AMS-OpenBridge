// KPI Phase 1 — the rules of kpi_calculation_logic/KPI-LOGIC.md (sections 2, 3 and 6), in one pure function. Every Overview
// KPI tile and every drill-down row is produced from Classify(), so the number and its proof cannot drift apart.
namespace Traverse.CplmApi.Services.Kpi;

public static class FleetKpiClassifier
{
    /// <summary>CHG-102 (Phase 6): the version of the rules below, stored with every analytics.cplm_kpi_daily row. BUMP IT
    /// whenever Classify / PerformanceLimits / DataReason / Matches change what a loop counts as: the daily job then
    /// recomputes the days whose gate results are still kept (older days stay as their own rule version decided them).
    /// v2 (CHG-226): while the engine refills after a Flink restart a loop is classified from its last real verdict in reach
    /// (FleetKpiSql / Data/RefillSql), freshness still from the newest row.
    /// v3 (CHG-340..342, loop types Phase 4): a loop with a declared normal mode is "in normal mode" by its share in that mode
    /// (normal_mode_pct); the role exclusions get their own reasons; EXCLUDED_COUNTED_ON_PARTNER is assessed and counted on the
    /// partner (CountedOnPartner); the new Cascade open KPI. A loop outside a cascade without a declared normal mode is
    /// classified exactly as by v2 - the bump only re-stores the kept days once, so stored cascade days count the new rules.</summary>
    public const int RuleVersion = 5;   // v4 = CHG-420: a declared normal mode / a cascade is judged only against a declared duty
    // v5 = CHG-419 (R02 12.3, health mask): an instrument-health excluded window (its PV interval is masked) feeds no time-share
    //      KPI (mode, manual, saturated, cascade open); CHG-415: EXCLUDED_NOT_SUPPORTED gets its own reason NOT_SUPPORTED

    /// <summary>Drill-down keys, in tile order. "all" lists every monitored loop.</summary>
    public static readonly string[] Keys = new[]
    {
        "all", "acceptable", "finding", "symptom", "no-fault-limited", "oscillating", "valve", "effort",
        "normal-mode", "out-of-mode", "manual-mode", "saturated", "not-assessable", "stale", "never-evaluated", "assessed",
        "periodic", "capability",   // Task 7: the Performance tiles
        FleetKpiCascade.CountedKey, FleetKpiCascade.OpenKey,   // CHG-342 / CHG-341 (loop types Phase 4)
    }.Concat(FleetKpiDetected.Keys).ToArray();                 // CHG-456: the "+N detected" lists

    private static readonly Dictionary<string, string> ExcludedReason = new(StringComparer.OrdinalIgnoreCase)
    {
        ["EXCLUDED_MODE"] = "MANUAL_MODE",
        ["EXCLUDED_OPERATING_REGION"] = "OUTSIDE_OPERATING_REGION",
        ["EXCLUDED_INSTRUMENT_HEALTH"] = "INSTRUMENT_HEALTH",
        ["EXCLUDED_DATA_QUALITY"] = "BAD_QUALITY",
        ["EXCLUDED_SENSOR"] = "SENSOR_FAULT",
        // CHG-340: the role exclusions of a cascade member (the engine's Phase 2 verdicts), each with its own reason
        ["EXCLUDED_WAITING_FOR_SLAVE"] = "WAITING_FOR_SLAVE",
        ["EXCLUDED_BYPASSED"] = "BYPASSED",
        ["EXCLUDED_NOT_CONTROLLING"] = "NOT_CONTROLLING",
        // CHG-415 (R02 13 / 18): a declared voted / median / compensated PV, a batch recipe or a multi-stage cascade
        ["EXCLUDED_NOT_SUPPORTED"] = "NOT_SUPPORTED",
    };

    /// <summary>CHG-419 (R02 12.3): the engine excludes a window whose used PV has masked time (F / bad / C, health_lanes.window.
    /// pv_mask) as a whole, so its mode, saturation and cascade shares still count that masked time: they are not measured.</summary>
    public static bool HealthMasked(KpiLoopRow r) =>
        string.Equals((r.Diagnosis ?? "").Trim(), "EXCLUDED_INSTRUMENT_HEALTH", StringComparison.OrdinalIgnoreCase);

    /// <summary>CHG-340: whether the loop declares its own normal mode (the window then carries normal_mode).</summary>
    public static bool DeclaresNormalMode(KpiLoopRow r) => !string.IsNullOrWhiteSpace(r.NormalMode);

    /// <summary>CHG-340: the share a loop's "in normal mode" is judged by - the declared mode's share for a loop that declares
    /// one (null = not measured), else AUTO / CASCADE as before. CHG-420 (SME review R02 15.2 / D10): a declared normal mode is
    /// judged only against a declared required duty, on closed-when-required over the required-and-known time; without a duty
    /// (or with no required-known time) there is no verdict (null), never 0 or 100 %.</summary>
    public static double? ModePct(KpiLoopRow r) => DeclaresNormalMode(r)
        ? r.NormalModeDetail is { DutyDeclared: true } d ? d.RequiredPct : null
        : r.AutoPct;

    /// <summary>CHG-420: a declared normal mode without a declared duty - its known mode time is information, not a verdict.</summary>
    public static bool DutyPending(KpiLoopRow r) => DeclaresNormalMode(r) && r.NormalModeDetail is not { DutyDeclared: true };

    public static KpiLoop Classify(KpiLoopRow r, KpiThresholds t, DateTimeOffset now)
    {
        var age = r.WindowEnd is { } we ? (now - we).TotalSeconds : (double?)null;
        var fresh = age is not null && age <= t.FreshSeconds;
        // Mode and saturation are read from the loop's CURRENT window only (fresh) — a week-old AUTO % is not today's.
        // CHG-419: never from a window whose PV time is health-masked (the shares include the masked time).
        var timeShares = fresh && !HealthMasked(r);
        var modePct = ModePct(r);                                                                // CHG-340
        var modeMeasured = timeShares && modePct is not null;
        var satMeasured = timeShares && r.SaturationPct is not null;
        var inMode = modeMeasured && modePct!.Value >= t.NormalModeMin;
        var saturated = satMeasured && r.SaturationPct!.Value > t.SaturationMax;
        var manualMeasured = timeShares && r.ManualPct is not null;                             // CHG-089
        var inManual = manualMeasured && r.ManualPct!.Value >= t.ManualModeMin;
        var (cascadeMeasured, cascadeOpen) = FleetKpiCascade.Measure(r, timeShares, t);         // CHG-341

        KpiLoop Make(KpiState s, string? reason = null, KpiOutcome o = KpiOutcome.None, string? band = null, string? family = null,
            IReadOnlyList<string>? limitedBy = null) =>
            new(r, s, reason, o, band, family, fresh, modeMeasured, inMode, satMeasured, saturated, age, manualMeasured, inManual, limitedBy,
                cascadeMeasured, cascadeOpen);

        if (r.WindowEnd is null) return Make(KpiState.NeverEvaluated);
        if (!fresh) return Make(KpiState.Stale);

        var d = (r.Diagnosis ?? "").Trim().ToUpperInvariant();
        if (d is "" or "PENDING") return Make(KpiState.NotAssessable, "NOT_YET_JUDGED");
        if (d == "INSUFFICIENT_DATA") return Make(KpiState.NotAssessable, DataReason(r, t));
        // CHG-342: the affected loop of a pair problem - judged, and its problem counted once, on the partner loop
        if (d == FleetKpiCascade.CountedDiagnosis) return Make(KpiState.Assessed, FleetKpiCascade.CountedReason, KpiOutcome.CountedOnPartner);
        if (d.StartsWith("EXCLUDED", StringComparison.Ordinal))
            return Make(KpiState.NotAssessable, ExcludedReason.GetValueOrDefault(d, "EXCLUDED_OTHER"));

        // A verdict. No fault identified = NO_CALL (evidence < 35) or INSUFFICIENT_EVIDENCE (no family qualified). That is a
        // DIAGNOSTIC result; "performing acceptably" is a PERFORMANCE one and needs its own criteria (CHG-093, SME review 2 #12):
        // in normal mode, not at an OP limit (no authority), the good-error share at or above the profile floor (G3 PASS) and
        // no strong actuator activity (G4 not STRONG). A G3 that was not evaluated is not a pass.
        if (d is "NO_CALL" or "INSUFFICIENT_EVIDENCE")
        {
            // CHG-420: while a declared normal mode has no declared duty, "performing acceptably" asks what every loop is asked
            // (closed-loop AUTO / CASCADE share), never a duty compliance it cannot know
            var perfInMode = DutyPending(r) ? fresh && r.AutoPct is { } ap && ap >= t.NormalModeMin : inMode;
            var limits = PerformanceLimits(r, perfInMode, saturated);
            return Make(KpiState.Assessed, null, limits.Count == 0 ? KpiOutcome.Acceptable : KpiOutcome.NoFaultLimited, d, null, limits);
        }
        var cut = d.IndexOf('_');
        var band = cut > 0 ? d[..cut] : d;
        var family = cut > 0 ? d[(cut + 1)..] : null;
        var outcome = band switch
        {
            "SUSPECTED" or "CONFIRMED" => KpiOutcome.Finding,     // Q2: established findings only
            "DETECTED" or "CLASSIFIED" => KpiOutcome.SymptomOnly,
            _ => KpiOutcome.Unrecognised,
        };
        return Make(KpiState.Assessed, null, outcome, outcome == KpiOutcome.Unrecognised ? null : band, family);
    }

    /// <summary>CHG-093: the performance criteria a no-fault loop misses (empty = performing acceptably).</summary>
    public static IReadOnlyList<string> PerformanceLimits(KpiLoopRow r, bool inMode, bool saturated)
    {
        var limits = new List<string>(4);
        if (!inMode) limits.Add("OUT_OF_MODE");
        if (saturated) limits.Add("SATURATED");
        var g3 = (r.G3Status ?? "").Trim().ToUpperInvariant();
        if (g3 is "WARN" or "FAIL") limits.Add("G3_BELOW_FLOOR");
        else if (g3 != "PASS") limits.Add("G3_NOT_EVALUATED");
        if (string.Equals(r.G4Status?.Trim(), "STRONG", StringComparison.OrdinalIgnoreCase)) limits.Add("G4_STRONG");
        return limits;
    }

    /// <summary>Why an INSUFFICIENT_DATA window could not be judged: the engine's own G0 reason when it wrote one, else the inputs.</summary>
    private static string DataReason(KpiLoopRow r, KpiThresholds t)
    {
        var g0 = (r.Gate0Reason ?? "").Trim().ToUpperInvariant();
        if (g0.Contains("QUALITY")) return "BAD_QUALITY";
        if (g0.Contains("INCOMPLETE") || g0.Contains("COVERAGE")) return "INCOMPLETE_DATA";
        if (r.BadQualityPct is { } bq && bq >= t.G0BadQualityMax) return "BAD_QUALITY";
        if (r.Completeness is { } c && c < t.G0CompletenessMin) return "INCOMPLETE_DATA";
        return "DATA_QUALIFICATION";
    }

    /// <summary>Whether a classified loop belongs to a drill-down key (the same predicate the tile count uses).</summary>
    public static bool Matches(KpiLoop l, string key, string? reason = null) => key switch
    {
        "all" => true,
        "assessed" => l.State == KpiState.Assessed,
        "acceptable" => l.Outcome == KpiOutcome.Acceptable,
        "finding" => l.Outcome == KpiOutcome.Finding,
        "symptom" => l.Outcome == KpiOutcome.SymptomOnly,
        "no-fault-limited" => l.Outcome == KpiOutcome.NoFaultLimited,
        // the Performance "Periodic diagnosis" tile: oscillation or valve family at detected or stronger (FleetKpiPerformance.Summarise)
        "periodic" => l.State == KpiState.Assessed && l.Family is "OSCILLATION" or "FINAL_ELEMENT_NONLINEARITY",
        // the "Diagnostic capability" gap: VP expected but not mapped (a registry fact, so any state)
        "capability" => l.Row.VpExpectedUnmapped,
        "oscillating" => l.Outcome == KpiOutcome.Finding && l.Family == "OSCILLATION",
        "valve" => l.Outcome == KpiOutcome.Finding && l.Family == "FINAL_ELEMENT_NONLINEARITY",
        "effort" => l.Outcome == KpiOutcome.Finding && l.Family == "EXCESSIVE_EFFORT",
        "normal-mode" => l.InNormalMode,
        "out-of-mode" => l.NormalModeMeasured && !l.InNormalMode,
        "manual-mode" => l.InManualMode,
        "saturated" => l.Saturated,
        "not-assessable" => l.State == KpiState.NotAssessable && (reason is null || string.Equals(l.Reason, reason, StringComparison.OrdinalIgnoreCase)),
        "stale" => l.State == KpiState.Stale,
        "never-evaluated" => l.State == KpiState.NeverEvaluated,
        FleetKpiCascade.CountedKey => l.Outcome == KpiOutcome.CountedOnPartner,         // CHG-342
        FleetKpiCascade.OpenKey => l.CascadeCounted && l.CascadeOpen,                    // CHG-341: once per cascade
        _ when key.StartsWith("bar-", StringComparison.Ordinal) => FleetKpiBar.StateOf(l) == key,   // CHG-127
        _ => FleetKpiDetected.Matches(l, key),                                                     // CHG-456; false for any other key
    };

    /// <summary>CHG-170: the newest result of the window kind across the loops (each loop's newest LIVE row of any diagnosis,
    /// the row the Stale KPI judges); null when no loop has one. GET fleet/kpis returns it as `newestResultAt`, so Overview,
    /// Performance and Pipeline Health state one age with one rule (Stale once older than FreshSeconds).</summary>
    public static DateTimeOffset? NewestResultAt(IEnumerable<KpiLoop> loops) => loops.Max(l => l.Row.WindowEnd);

    /// <summary>The figure of one list (GET loops): a card's, a bar state's or a detected list's; null for a key without one.</summary>
    public static KpiFigure? ListFigure(IReadOnlyList<KpiLoop> loops, KpiThresholds t, string key) =>
        TrendFigures(loops, t).Concat(FleetKpiBar.Figures(loops, t)).FirstOrDefault(f => f.Key == key);

    /// <summary>What a trend point counts: the cards, then the detected lists (CHG-456). The cards themselves (GET fleet/kpis) carry
    /// only the detected count, so a screen that draws every figure draws no new card.</summary>
    public static IEnumerable<KpiFigure> TrendFigures(IReadOnlyList<KpiLoop> loops, KpiThresholds t) =>
        Figures(loops, t).Concat(FleetKpiDetected.Figures(loops, t));

    /// <summary>The Overview figures, each counted with Matches() over the same classified loops.</summary>
    public static IReadOnlyList<KpiFigure> Figures(IReadOnlyList<KpiLoop> loops, KpiThresholds t)
    {
        var figures = BaseFigures(loops, t);
        // CHG-341 / CHG-342: shown only where the scope has a measured cascade / a loop counted on its partner
        var cascades = loops.Count(l => l.CascadeCounted && l.CascadeMeasured);
        var fresh = $"newest {t.WindowKind} result ≤ {t.FreshSeconds / 60} min old";
        if (cascades > 0)
            figures.Add(new KpiFigure(FleetKpiCascade.OpenKey, "Cascade open", loops.Count(l => Matches(l, FleetKpiCascade.OpenKey)), cascades,
                "measured cascades", $"A cascade that should be closed was closed < {t.CascadeClosedMin:P0} of the time its state was known " +
                $"in the {t.WindowKind} window (counted once per cascade, on its slave loop), {fresh}"));
        var counted = loops.Count(l => Matches(l, FleetKpiCascade.CountedKey));
        if (counted > 0)
            figures.Add(new KpiFigure(FleetKpiCascade.CountedKey, "Counted on partner loop", counted, loops.Count(l => l.State == KpiState.Assessed),
                "assessed loops", $"The problem this cascade member shows is counted once, on its partner loop (one problem per pair), {fresh}"));
        return figures;
    }

    private static List<KpiFigure> BaseFigures(IReadOnlyList<KpiLoop> loops, KpiThresholds t)
    {
        int Count(string key) => loops.Count(l => Matches(l, key));
        var monitored = loops.Count;
        var assessed = Count("assessed");
        var modeMeasured = loops.Count(l => l.NormalModeMeasured);
        var satMeasured = loops.Count(l => l.SaturationMeasured);
        var manualMeasured = loops.Count(l => l.ManualModeMeasured);
        var fresh = $"newest {t.WindowKind} result ≤ {t.FreshSeconds / 60} min old";
        // CHG-340: said only where a loop in the scope is judged by its own declared normal mode
        var declared = loops.Any(l => DeclaresNormalMode(l.Row))
            ? "; a loop with a declared normal mode: time in that mode when required (of the required and known time), judged only when its required duty is declared" : "";
        return new List<KpiFigure>
        {
            new KpiFigure("acceptable", "Performing acceptably", Count("acceptable"), monitored, "monitored loops",
                $"No fault identified (NO_CALL / INSUFFICIENT_EVIDENCE), in normal mode ≥ {t.NormalModeMin:P0}, not at an OP limit > {t.SaturationMax:P0}, " +
                $"good-error share at or above the profile floor (G3 pass), actuator activity not strong (G4), {fresh}"),
            // CHG-089: the normal-mode KPI is shown as "In auto mode" (same key and rule); "In manual mode" is new
            new KpiFigure("normal-mode", "In auto mode", Count("normal-mode"), modeMeasured, "loops with a measured mode",
                $"AUTO / CASCADE ≥ {t.NormalModeMin:P0} of the {t.WindowKind} window (> {1 - t.NormalModeMin:P0} out of design mode = out of mode){declared}, {fresh}"),
            new KpiFigure("manual-mode", "In manual mode", Count("manual-mode"), manualMeasured, "loops with a measured manual share",
                $"MANUAL ≥ {t.ManualModeMin:P0} of the {t.WindowKind} window (operated by hand most of the time), {fresh}"),
            new KpiFigure("oscillating", "Oscillating", Count("oscillating"), assessed, "assessed loops",
                $"Suspected or confirmed oscillation (evidence ≥ 75), {fresh}", FleetKpiDetected.CountFor(loops, "oscillating")),
            new KpiFigure("valve", "Suspected valve problem", Count("valve"), assessed, "assessed loops",
                $"Suspected or confirmed final-element nonlinearity (stiction / backlash), {fresh}", FleetKpiDetected.CountFor(loops, "valve")),
            new KpiFigure("effort", "Excessive actuator effort", Count("effort"), assessed, "assessed loops",
                $"Suspected or confirmed excessive effort (OP travel / reversals), {fresh}", FleetKpiDetected.CountFor(loops, "effort")),
            new KpiFigure("saturated", "Saturated / at limit", Count("saturated"), satMeasured, "loops with a measured OP",
                $"OP fully open or closed > {t.SaturationMax:P0} of the window, {fresh}"),
            new KpiFigure("not-assessable", "Not assessable", Count("not-assessable"), monitored, "monitored loops",
                $"Fresh window could not be judged: incomplete data (< {t.G0CompletenessMin:P0}), bad quality, manual mode, outside region or instrument fault"),
            new KpiFigure("stale", "Stale", Count("stale"), monitored, "monitored loops",
                $"Newest {t.WindowKind} result older than {t.FreshSeconds / 60} min — the pipeline or feed stopped producing"),
            new KpiFigure("never-evaluated", "Never evaluated", Count("never-evaluated"), monitored, "monitored loops",
                $"No {t.WindowKind} result yet — onboarding or mapping gap"),
        };
    }
}
