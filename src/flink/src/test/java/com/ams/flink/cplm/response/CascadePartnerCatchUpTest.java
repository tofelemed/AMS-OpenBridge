package com.ams.flink.cplm.response;

import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.response.cascade.CascadeResponseContext;
import com.ams.flink.cplm.response.cascade.CascadeResponseStep;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.junit.Test;

import java.util.ArrayList;
import java.util.Comparator;
import java.util.List;
import java.util.function.DoubleFunction;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

/**
 * CHG-447 (lab run 7, 20 Dec 2026): a cascade master's open set-point event was censored CASCADE_NOT_CLOSED although the
 * slave stayed in CAS - the job read the master's Kafka partition more than 30 s (event time) ahead of the slave's, as while
 * catching up after a start, so the master's key had no slave sample within the age limit. Now a missing / too-old slave
 * sample holds the last known slave mode for an open master event; only a slave mode seen not closed censors it, also when
 * that copy arrives after the master's own samples of the same time. Opening an event still needs the slave seen in time.
 * End to end through the live operator ({@link CascadeResponseLiveTest#run}).
 */
public class CascadePartnerCatchUpTest {
    static final String MASTER = CascadeResponseLiveTest.MASTER, SLAVE = CascadeResponseLiveTest.SLAVE;
    /** The master's first set-point step is at 600 s; its event opens at 630 s (the 30 s event dwell). */
    static final double GAP_FROM_S = 640;

    /** One delivery: the sample and when the job reads it (s; the slave first at equal times, as {@code interleaved()}). */
    private static final class Delivery {
        final CplmNormalizedSample s;
        final double atS;
        final int order;

        Delivery(CplmNormalizedSample s, double atS, int order) {
            this.s = s;
            this.atS = atS;
            this.order = order;
        }
    }

    /**
     * The pair's samples in the order the job reads them: the master's on time; the slave's from {@link #GAP_FROM_S} either
     * dropped up to {@code dropToS} or read {@code lagS} late (its partition behind the master's).
     */
    private static List<CplmNormalizedSample> delivered(LoopSim.Pair p, double dropToS, double lagS) {
        List<Delivery> d = new ArrayList<>();
        int order = 0;
        for (int i = 0; i < p.slave.size(); i++) {
            CplmNormalizedSample sl = p.slave.get(i);
            double t = (sl.eventTsMs - LoopSim.T0_MS) / 1000.0;
            boolean late = t >= GAP_FROM_S;
            if (!(late && t < dropToS)) d.add(new Delivery(sl, t + (late ? lagS : 0), order++));
            d.add(new Delivery(p.master.get(i), t, order++));
        }
        d.sort(Comparator.<Delivery>comparingDouble(x -> x.atS).thenComparingInt(x -> x.order));
        List<CplmNormalizedSample> out = new ArrayList<>(d.size());
        for (Delivery x : d) out.add(x.s);
        return out;
    }

    private static LoopSim.Pair pair(DoubleFunction<String> slaveMode) {
        return CascadeResponseLiveTest.members(LoopSim.cascade(MASTER, SLAVE, 3600, 1800, slaveMode, t -> "AUT"));
    }

    private static String censor(JsonNode r) {
        return r.path("subgates").path("B").path("outputs").path("censor_reason").asText();
    }

    private static List<JsonNode> master(List<CplmNormalizedSample> in) throws Exception {
        return CascadeResponseLiveTest.run(in).of(MASTER);
    }

    @Test
    public void slaveSamplesMissingFor60sDoNotCensorTheOpenMasterEvent() throws Exception {
        List<JsonNode> base = master(pair(t -> "CAS").interleaved());
        List<JsonNode> gap = master(delivered(pair(t -> "CAS"), GAP_FROM_S + 60, 0));
        assertFalse("the in-time run has outer events", base.isEmpty());
        assertEquals("the same events as with every slave sample in time", base.size(), gap.size());
        for (int i = 0; i < base.size(); i++) {
            JsonNode b = base.get(i), g = gap.get(i);
            assertFalse("not censored for a missing slave sample", "CASCADE_NOT_CLOSED".equals(censor(g)));
            assertEquals(b.path("event_id").asText(), g.path("event_id").asText());
            assertEquals(b.path("evaluation_state").asText(), g.path("evaluation_state").asText());
            assertEquals(censor(b), censor(g));
            assertEquals(b.path("window_end_ms").asLong(), g.path("window_end_ms").asLong());
        }
        JsonNode c = gap.get(0).path("cascade");
        assertEquals("CLOSED", c.path("state_at_end").asText());
        assertEquals("held samples are named", 30, c.path("partner_held_samples").asInt(), 1);
        assertEquals("held CLOSED counts as closed", 1.0, c.path("closed_share").asDouble(), 0);
        assertTrue("an event without held samples has no such key", base.get(0).path("cascade").path("partner_held_samples").isMissingNode());
    }

    @Test
    public void aSlaveSeenInAutInsideTheOpenEventStillCensorsIt() throws Exception {
        // no slave sample from 640 s to 700 s, then the slave is seen in AUT: the cascade opened - censored there, as before
        List<JsonNode> m = master(delivered(pair(t -> t < 700 ? "CAS" : "AUT"), 700, 0));
        assertFalse(m.isEmpty());
        JsonNode r = m.get(0);
        assertEquals("CASCADE_NOT_CLOSED", censor(r));
        assertEquals("OPEN", r.path("cascade").path("state_at_end").asText());
        assertEquals("AUT", r.path("cascade").path("partner_mode_at_end").asText());
        assertFalse("the closing sample saw the slave", r.path("cascade").path("partner_held_at_end").asBoolean());
        assertTrue(r.path("cascade").path("partner_held_samples").asInt() > 0);
        assertEquals(LoopSim.T0_MS + 700_100, r.path("window_end_ms").asLong());
    }

    @Test
    public void noMasterEventOpensWhileTheSlaveIsUnknown() throws Exception {
        // the slave's partition 60 s behind from 640 s on: the first event (opened in time) completes as with the slave in time;
        // the 2400 s step finds no slave sample within 30 s - no event opens (unchanged: unknown at the step = no event)
        List<JsonNode> base = master(pair(t -> "CAS").interleaved());
        List<JsonNode> lag = master(delivered(pair(t -> "CAS"), 0, 60));
        assertTrue("the in-time run captures the 2400 s step too", base.size() >= 2);
        assertEquals("only the event opened while the slave was in time", 1, lag.size());
        assertEquals(base.get(0).path("event_id").asText(), lag.get(0).path("event_id").asText());
        assertEquals(base.get(0).path("evaluation_state").asText(), lag.get(0).path("evaluation_state").asText());
        assertEquals(censor(base.get(0)), censor(lag.get(0)));
        assertEquals(base.get(0).path("window_end_ms").asLong(), lag.get(0).path("window_end_ms").asLong());
    }

    @Test
    public void aLateSlaveCopyInAutCensorsTheOpenEventAtItsInstant() throws Exception {
        // the slave leaves CAS at 700 s, but its partition is 60 s behind: the AUT copy arrives after the master's 760 s sample;
        // the master's next sample censors the event CASCADE_NOT_CLOSED at 700 s, where the cascade opened
        List<JsonNode> m = master(delivered(pair(t -> t < 700 ? "CAS" : "AUT"), 0, 60));
        assertFalse(m.isEmpty());
        JsonNode r = m.get(0);
        assertEquals("CASCADE_NOT_CLOSED", censor(r));
        assertEquals(LoopSim.T0_MS + 700_000, r.path("window_end_ms").asLong());
        JsonNode c = r.path("cascade");
        assertEquals("AUT", c.path("partner_mode_at_end").asText());
        assertEquals("OPEN", c.path("state_at_end").asText());
        assertEquals("CLOSED", c.path("state_at_start").asText());
        assertEquals("one event: no later step opens while the slave is behind", 1, m.size());
    }

    @Test
    public void onlyALateNotClosedCopyInsideTheOpenEventIsKept() {
        CascadeResponseContext ctx = new CascadeResponseContext();
        ctx.role = "MASTER";
        ctx.partnerLoopId = SLAVE;
        ctx.openEventId = "e1";
        ctx.startOwnMode = "AUT";
        ctx.startTsMs = 1_000;
        ctx.lastOwnTsMs = 5_000;
        assertFalse("CAS: closed", CascadeResponseStep.onPartnerSample(LoopSim.sample(SLAVE, "FIC", 3_000, 40, 40, 50, "CAS"), ctx));
        assertFalse("in time: the next own sample reads it", CascadeResponseStep.onPartnerSample(LoopSim.sample(SLAVE, "FIC", 6_000, 40, 40, 50, "AUT"), ctx));
        assertFalse("before the event", CascadeResponseStep.onPartnerSample(LoopSim.sample(SLAVE, "FIC", 1_000, 40, 40, 50, "AUT"), ctx));
        assertFalse("another loop", CascadeResponseStep.onPartnerSample(LoopSim.sample("FIC9", "FIC", 3_000, 40, 40, 50, "AUT"), ctx));
        assertTrue(CascadeResponseStep.onPartnerSample(LoopSim.sample(SLAVE, "FIC", 4_000, 40, 40, 50, "AUT"), ctx));
        assertTrue("the earliest is kept", CascadeResponseStep.onPartnerSample(LoopSim.sample(SLAVE, "FIC", 2_000, 40, 40, 50, "MAN"), ctx));
        assertFalse(CascadeResponseStep.onPartnerSample(LoopSim.sample(SLAVE, "FIC", 3_000, 40, 40, 50, "AUT"), ctx));
        assertEquals(2_000, ctx.lateNotClosedTsMs);
        assertEquals("MAN", ctx.lateNotClosedMode);
        ctx.role = "SLAVE";
        ctx.partnerLoopId = MASTER;
        ctx.lateNotClosedTsMs = 0;
        assertFalse("never on the slave side", CascadeResponseStep.onPartnerSample(LoopSim.sample(MASTER, "TIC", 4_000, 40, 40, 50, "MAN"), ctx));
    }
}
