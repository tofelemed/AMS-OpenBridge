package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmLoopStructure;
import org.junit.Test;

import static com.ams.flink.cplm.structure.Phase5Samples.structure;
import static org.junit.Assert.*;

/** R02 section 10 (CHG-401 / CHG-404, H3 + M10): the one branch map - u_j = f_j(parent output, split configuration). */
public class BranchMapTest {

    /** E06: u_A = clip(2u, 0, 100), u_B = clip(2(u - 50), 0, 100). */
    static final String E06 = "{\"aClosedAt\":0,\"aOpenAt\":50,\"bClosedAt\":50,\"bOpenAt\":100,\"splitDeadBand\":0}";
    /** E08: u_A = clip(100(55 - u)/55), u_B = clip(100(u - 45)/55). */
    static final String E08 = "{\"aClosedAt\":55,\"aOpenAt\":0,\"bClosedAt\":45,\"bOpenAt\":100,\"splitDeadBand\":0}";

    private static CplmLoopStructure split(String settings) {
        return structure("P1", "SPLIT_RANGE", "MASTER", null, settings);
    }

    @Test
    public void e06BranchCommandsFromTheParentOutput() {
        BranchMap m = BranchMap.of(split(E06).memberships[0]);
        assertEquals(98.0, m.branch("A").demand(49), 1e-9);
        assertEquals(0.0, m.branch("B").demand(49), 1e-9);
        assertEquals(100.0, m.branch("A").demand(51), 1e-9);
        assertEquals(2.0, m.branch("B").demand(51), 1e-9);
    }

    @Test
    public void e08OverlapCommandsBothValvesTo9Point0909() {
        BranchMap m = BranchMap.of(split(E08).memberships[0]);
        assertEquals(9.0909, m.branch("A").demand(50), 1e-4);
        assertEquals(9.0909, m.branch("B").demand(50), 1e-4);
        assertEquals(BranchMap.OVERLAP, m.regime(50));
        assertNull("overlap is no single side", SplitRangeRules.side(split(E08).memberships[0], 50));
    }

    @Test
    public void theVpCommandIsTheConfirmedBranchCommandOrUnavailable() {
        assertEquals("not a split range: the output itself", 42.0, BranchMap.vpCommand(null, 42.0), 0);
        assertTrue("D06: VP not confirmed to a valve - no command, never both valves",
                Double.isNaN(BranchMap.vpCommand(split(E06), 49)));
        CplmLoopStructure b = split("{\"aClosedAt\":0,\"aOpenAt\":50,\"bClosedAt\":50,\"bOpenAt\":100,\"vpBranch\":\"b\"}");
        assertEquals(2.0, BranchMap.vpCommand(b, 51), 1e-9);
        CplmLoopStructure bypassed = split("{\"aClosedAt\":0,\"aOpenAt\":50,\"bClosedAt\":50,\"bOpenAt\":100,\"vpBranch\":\"B\","
                + "\"bAvailable\":false}");
        assertTrue("a bypassed valve's position has no command to follow", Double.isNaN(BranchMap.vpCommand(bypassed, 51)));
    }

    @Test
    public void moreThanTwoValvesFromTheList() {
        CplmLoopStructure s = split("{\"branches\":[{\"name\":\"a\",\"closedAt\":0,\"openAt\":33},{\"name\":\"B\",\"closedAt\":33,"
                + "\"openAt\":66},{\"name\":\"C\",\"closedAt\":66,\"openAt\":100,\"available\":false}],\"vpBranch\":\"C\",\"splitDeadBand\":0}");
        BranchMap m = BranchMap.of(s.memberships[0]);
        assertEquals(3, m.branches.size());
        assertEquals("A", m.branches.get(0).name);
        assertFalse(m.branch("C").available);
        assertEquals("C", m.regime(80));
        assertNull("System Response's two-side geometry is not for three valves", SplitRangeRules.geometry(s.memberships[0]));
        assertNull(SplitRangeRules.side(s.memberships[0], 10));
    }

    @Test
    public void aLaggingPositionWithinTheToleranceFollows() {
        long[] ts = {0, 5_000, 10_000, 15_000};
        double[] cmd = {10, 20, 30, 40};
        assertFalse("the position 10 s behind its command follows", BranchMap.outsideWithLag(ts, cmd, 3, 20, 5, 10_000));
        assertTrue("further behind than the tolerance does not", BranchMap.outsideWithLag(ts, cmd, 3, 10, 5, 10_000));
    }
}
