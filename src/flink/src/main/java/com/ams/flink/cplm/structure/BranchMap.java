package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmLoopStructure;

import java.util.ArrayList;
import java.util.Collections;
import java.util.List;

/**
 * R02 section 10 (CHG-401 / CHG-404, items H3 + M10): the one branch map of a split range. Each valve (branch) j has its own
 * applied command u_j = f_j(parent output, split configuration): 0 % at its closed point, 100 % at its fully-open point,
 * clipped. Used everywhere a valve position is compared with a command - the split-range rules, the cascade pair's slave VP
 * check ({@link PairMeasures}) and G14 ({@code VpTrackingMath}) - so a VP is never compared with the untransformed parent
 * output.
 *
 * Branches come from the settings: the list {@code branches} (more than two valves) when present, else valves A and B from
 * the four split points. The controller's own VP belongs to the branch {@code vpBranch} names; when that is not declared
 * (R02 D06 pending) the VP is assigned to no branch and every check on it is unavailable - never to both valves.
 */
public final class BranchMap {

    /** One valve: where it is closed and fully open (controller output %), and whether it is available. */
    public static final class Branch {
        public final String name;
        public final double closedAt, openAt;
        /** False when declared bypassed / out of service; true when declared available or not declared. */
        public final boolean available;

        Branch(String name, double closedAt, double openAt, Boolean available) {
            this.name = name;
            this.closedAt = closedAt;
            this.openAt = openAt;
            this.available = available == null || available;
        }

        /** The applied command of this valve in % open for a parent output in %. */
        public double demand(double op) {
            double d = (op - closedAt) / (openAt - closedAt) * 100.0;
            return Math.max(0.0, Math.min(100.0, d));
        }

        /** The parent output is beyond the closed point by more than the dead band (the valve is commanded open). */
        public boolean active(double op, double deadBand) {
            return (op - closedAt) * Math.signum(openAt - closedAt) > deadBand;
        }
    }

    /** OVERLAP = two or more valves commanded open; GAP = none (designed gap or at the split point). */
    public static final String OVERLAP = "OVERLAP", GAP = "GAP";

    public final List<Branch> branches;
    public final double deadBand;
    /** The branch the controller's own VP measures; null = not confirmed. */
    public final String vpBranch;

    private BranchMap(List<Branch> branches, double deadBand, String vpBranch) {
        this.branches = Collections.unmodifiableList(branches);
        this.deadBand = deadBand;
        this.vpBranch = vpBranch;
    }

    /** The map of a split-range membership; null when no usable geometry is declared. */
    public static BranchMap of(CplmLoopStructure.Membership m) {
        if (m == null) return null;
        List<Branch> out = new ArrayList<>();
        if (m.branches != null && m.branches.length >= 2) {
            for (CplmLoopStructure.Branch b : m.branches) {
                if (b == null || b.name == null || b.closedAt == null || b.openAt == null || Math.abs(b.openAt - b.closedAt) < 1e-9) return null;
                out.add(new Branch(b.name, b.closedAt, b.openAt, b.available));
            }
        } else {
            if (m.aClosedAt == null || m.aOpenAt == null || m.bClosedAt == null || m.bOpenAt == null) return null;
            if (Math.abs(m.aOpenAt - m.aClosedAt) < 1e-9 || Math.abs(m.bOpenAt - m.bClosedAt) < 1e-9) return null;
            out.add(new Branch("A", m.aClosedAt, m.aOpenAt, m.aAvailable));
            out.add(new Branch("B", m.bClosedAt, m.bOpenAt, m.bAvailable));
        }
        String vp = null;
        for (Branch b : out) if (b.name.equals(m.vpBranch)) vp = b.name;
        return new BranchMap(out, SplitRangeRules.deadBand(m), vp);
    }

    /** The loop's split-range controller membership, or null. */
    public static CplmLoopStructure.Membership split(CplmLoopStructure s) {
        if (s == null || s.memberships == null) return null;
        for (CplmLoopStructure.Membership m : s.memberships) {
            if (m != null && RoleApplicability.SPLIT_CONTROLLER.equals(RoleApplicability.key(m.kind, m.role))) return m;
        }
        return null;
    }

    /**
     * The command the loop's own VP must follow, for a parent output in % (0-100): the output itself for a loop that is not a
     * split-range controller (unchanged), that valve's applied branch command for one whose VP branch is confirmed and
     * available; NaN (the VP check is unavailable) when the loop is a split-range controller with no confirmed branch, no
     * usable split map, or a bypassed VP branch.
     */
    public static double vpCommand(CplmLoopStructure s, double opPct) {
        CplmLoopStructure.Membership m = split(s);
        if (m == null) return opPct;
        BranchMap map = of(m);
        Branch b = map == null ? null : map.branch(map.vpBranch);
        return b == null || !b.available || !Double.isFinite(opPct) ? Double.NaN : b.demand(opPct);
    }

    /**
     * R02 section 7 (CHG-402, item L3): the position at sample {@code i} does not follow its command - it is further than
     * {@code band} from EVERY finite command value of the last {@code lagMs} (sample i included), so a positioner that lags
     * its command by a few seconds is not counted as a mismatch. {@code ts} ascending. False when no command is finite.
     */
    public static boolean outsideWithLag(long[] ts, double[] cmd, int i, double pos, double band, long lagMs) {
        boolean any = false;
        for (int j = i; j >= 0 && ts[i] - ts[j] <= lagMs; j--) {
            if (!Double.isFinite(cmd[j])) continue;
            any = true;
            if (Math.abs(pos - cmd[j]) <= band) return false;
        }
        return any;
    }

    public static long lagMs() {
        return (long) (TypeDefaults.VP_LAG_TOLERANCE_S * 1000);
    }

    public Branch branch(String name) {
        if (name == null) return null;
        for (Branch b : branches) if (b.name.equals(name)) return b;
        return null;
    }

    /**
     * The regime of one parent output: the one valve that modulates, OVERLAP (two or more modulate at once, E08) or GAP (none
     * is commanded open); null when not finite. A valve held fully open while the next one takes over (sequential capacity,
     * E06) does not modulate: the regime is the next valve's.
     */
    public String regime(double op) {
        if (!Double.isFinite(op)) return null;
        String one = null, lastFull = null;
        int active = 0, modulating = 0;
        for (Branch b : branches) {
            if (!b.active(op, deadBand)) continue;
            active++;
            if (b.demand(op) >= 100.0) { lastFull = b.name; continue; }
            modulating++;
            one = b.name;
        }
        if (active == 0) return GAP;
        if (modulating == 0) return lastFull;                    // every commanded valve fully open: the last one's end
        return modulating == 1 ? one : OVERLAP;
    }
}
