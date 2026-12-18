package com.ams.flink.cplm.response.cascade;

import com.ams.flink.cplm.structure.RoleDefaults;

/**
 * CHG-292 (loop types Phase 3, item 3.4): the cascade speed ratio from the two identified models - how much slower the
 * master's (outer) loop is than the slave's (inner) - replacing the Phase 2 proxy from CENTUM integral times.
 *
 * <ul>
 *   <li><b>Each model's effective time</b> (s): a self-regulating model's dead time plus its lags (theta + tau, or
 *       theta + tau1 + tau2: the time to about 63 % of an open-loop step); an integrating model has no settling lag, so its
 *       event's observed closed-loop t63 is used (basis CLOSED_LOOP_T63); without it the model cannot be placed.</li>
 *   <li><b>Inner first</b> (item 3.3): no ratio without an inner (slave) model - INNER_MODEL_MISSING; then the outer model
 *       (master, captured only while the cascade was closed) - OUTER_MODEL_MISSING.</li>
 *   <li><b>Not resolvable when the samples are too slow:</b> a model's effective time shorter than
 *       {@link #MIN_GRID_MULTIPLE} sample intervals of its event cannot be told apart from the sampling (SAMPLES_TOO_SLOW).
 *       When only the inner loop is too fast for its samples, the ratio is at least outer / ({@value #MIN_GRID_MULTIPLE} x
 *       grid): reported as {@code ratio_lower_bound}, the state stays NOT_RESOLVABLE.</li>
 *   <li><b>The bands</b> are the Phase 2 role defaults (SME note, L8): GOOD at 4 or more (10 preferred), POOR at 3 or less,
 *       ACCEPTABLE between.</li>
 * </ul>
 */
public final class SpeedRatio {
    /** A model's effective time must cover this many sample intervals of its event to be resolved. */
    public static final double MIN_GRID_MULTIPLE = 3.0;

    public final double ratio, lowerBound, innerTimeS, outerTimeS;
    public final String state, reason, innerBasis, outerBasis;

    private SpeedRatio(double ratio, String state, String reason, double lowerBound, Time inner, Time outer) {
        this.ratio = ratio;
        this.state = state;
        this.reason = reason;
        this.lowerBound = lowerBound;
        this.innerTimeS = inner == null ? Double.NaN : inner.seconds;
        this.outerTimeS = outer == null ? Double.NaN : outer.seconds;
        this.innerBasis = inner == null ? null : inner.basis;
        this.outerBasis = outer == null ? null : outer.basis;
    }

    /** One model's effective time and what it rests on; NaN seconds with the reason when it has none. */
    public static final class Time {
        public final double seconds;
        public final String basis, reason;

        Time(double seconds, String basis, String reason) {
            this.seconds = seconds;
            this.basis = basis;
            this.reason = reason;
        }

        boolean known() {
            return Double.isFinite(seconds) && seconds > 0;
        }
    }

    public static Time effectiveTime(PairModelNote n) {
        if (n == null) return null;
        double theta = Double.isFinite(n.deadTimeS) ? Math.max(0, n.deadTimeS) : 0;
        if (n.integrating) {
            return Double.isFinite(n.t63S) && n.t63S > 0 ? new Time(n.t63S, "CLOSED_LOOP_T63", null)
                    : new Time(Double.NaN, null, "INTEGRATING_WITHOUT_T63");
        }
        if (!Double.isFinite(n.timeConstantS)) return new Time(Double.NaN, null, "NO_EFFECTIVE_TIME");
        double t = theta + Math.max(0, n.timeConstantS);
        return t > 0 ? new Time(t, "DEAD_TIME_PLUS_LAGS", null) : new Time(Double.NaN, null, "NO_EFFECTIVE_TIME");
    }

    static boolean resolved(Time t, PairModelNote n) {
        return !(Double.isFinite(n.sampleGridS) && n.sampleGridS > 0) || t.seconds >= MIN_GRID_MULTIPLE * n.sampleGridS;
    }

    /** The ratio of the pair; never null. */
    public static SpeedRatio of(PairModelNote inner, PairModelNote outer) {
        if (inner == null) return notResolvable("INNER_MODEL_MISSING", Double.NaN, null, effectiveTime(outer));
        Time ti = effectiveTime(inner);
        if (outer == null) return notResolvable("OUTER_MODEL_MISSING", Double.NaN, ti, null);
        Time to = effectiveTime(outer);
        if (!ti.known()) return notResolvable(ti.reason, Double.NaN, ti, to);
        if (!to.known()) return notResolvable(to.reason, Double.NaN, ti, to);
        if (!resolved(to, outer)) return notResolvable("SAMPLES_TOO_SLOW", Double.NaN, ti, to);
        if (!resolved(ti, inner)) {
            double bound = to.seconds / (MIN_GRID_MULTIPLE * inner.sampleGridS);
            return notResolvable("SAMPLES_TOO_SLOW", bound, ti, to);
        }
        double r = to.seconds / ti.seconds;
        return new SpeedRatio(r, band(r), null, Double.NaN, ti, to);
    }

    /** The Phase 2 bands (RoleDefaults): POOR at or below 3, GOOD at or above 4, else ACCEPTABLE. */
    public static String band(double r) {
        return r <= RoleDefaults.SPEED_RATIO_POOR_MAX ? "POOR" : r >= RoleDefaults.SPEED_RATIO_GOOD ? "GOOD" : "ACCEPTABLE";
    }

    private static SpeedRatio notResolvable(String reason, double bound, Time inner, Time outer) {
        return new SpeedRatio(Double.NaN, "NOT_RESOLVABLE", reason, bound, inner, outer);
    }
}
