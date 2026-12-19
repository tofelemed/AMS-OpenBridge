package com.ams.flink.cplm.response;

import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.health.HealthModes;
import com.ams.flink.cplm.health.HealthTimeline;
import com.ams.flink.cplm.health.LoopBindings;
import com.ams.flink.cplm.health.LoopHealthContextRecord;
import org.apache.flink.api.common.typeinfo.Types;
import org.apache.flink.runtime.state.hashmap.HashMapStateBackend;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;
import org.apache.flink.streaming.api.operators.co.KeyedCoProcessOperator;
import org.apache.flink.streaming.runtime.streamrecord.StreamRecord;
import org.apache.flink.streaming.util.KeyedTwoInputStreamOperatorTestHarness;
import org.junit.Test;

import java.util.ArrayList;
import java.util.List;
import java.util.concurrent.ConcurrentLinkedQueue;

import static com.ams.flink.cplm.health.H2Fixtures.binding;
import static com.ams.flink.cplm.health.H2Fixtures.bindings;
import static com.ams.flink.cplm.health.H2Fixtures.interval;
import static com.ams.flink.cplm.health.H2Fixtures.lane;
import static com.ams.flink.cplm.health.H2Fixtures.list;
import static com.ams.flink.cplm.health.H2Fixtures.of;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

/**
 * CHG-308 / CHG-309 (loop types H2 design section 9): an event captured while the loop's PV transmitter or valve positioner is
 * failed (F) or in a function check (C) never teaches a model under ENFORCE; under WATCH only a note says it would have been
 * excluded. The standalone loop of {@link LoopTypesPhase3ParityTest} (frozen digests) is the baseline: no health, healthy
 * devices, a short fault and WATCH (the note removed) all give its byte-identical records; the live operator and the bounded
 * replay (response recalculation) decide the same events.
 */
public class ResponseHealthGateTest {
    private static final ObjectMapper M = new ObjectMapper();
    private static final String L1 = "FIC20401";
    private static final int SECONDS = 4 * 3600;
    private static final long T0 = LoopSim.T0_MS;
    /** Inside the event of the set-point step at 2400 s (40 min). */
    private static final long FAULT_FROM = T0 + 2500_000L, FAULT_TO = T0 + 2700_000L;

    private static LoopBindings pvVp(boolean enforce) {
        return enforce
                ? bindings(L1, of(binding("pv", "PV", "PRIMARY", "TT-1", T0, null, null),
                        binding("vp", "VP", "PRIMARY", "ZV-1", T0, null, null)), HealthModes.ENFORCE, T0)
                : bindings(L1, of(binding("pv", "PV", "PRIMARY", "TT-1", T0, null, null),
                        binding("vp", "VP", "PRIMARY", "ZV-1", T0, null, null)));
    }

    /** The PV transmitter OK, in {@code state} from {@code from} to {@code to}, OK after; the positioner OK throughout. */
    private static List<LoopHealthContextRecord> pvFault(boolean enforce, String state, long from, long to) {
        LoopBindings lb = pvVp(enforce);
        return list(lane(lb, 0, interval("TT-1", "OK", T0, from), T0), lane(lb, 0, interval("TT-1", state, from, to), from),
                lane(lb, 0, interval("TT-1", "OK", to, null), to), lane(lb, 1, interval("ZV-1", "OK", T0, null), T0));
    }

    private static List<LoopHealthContextRecord> healthy(boolean enforce) {
        LoopBindings lb = pvVp(enforce);
        return list(lane(lb, 0, interval("TT-1", "OK", T0, null), T0), lane(lb, 1, interval("ZV-1", "OK", T0, null), T0));
    }

    /** The live operator with the health context joined: health records first (the compacted topic is read from the start). */
    static LoopTypesPhase3ParityTest.Live live(List<LoopHealthContextRecord> health) throws Exception {
        KeyedTwoInputStreamOperatorTestHarness<String, CplmNormalizedSample, LoopHealthContextRecord, String> h =
                new KeyedTwoInputStreamOperatorTestHarness<>(new KeyedCoProcessOperator<>(new ResponseHealthProcess(
                        ResponseJobConfig.fromArgs(LoopTypesPhase3ParityTest.NO_FIT_BUDGET), "LIVE", "")),
                        s -> s.loopId, r -> r.loopId, Types.STRING);
        h.setStateBackend(new HashMapStateBackend());
        h.open();
        for (LoopHealthContextRecord r : health) h.processElement2(new StreamRecord<>(r, r.emittedAtMs));
        for (CplmNormalizedSample s : LoopSim.standalone(L1, SECONDS)) h.processElement1(new StreamRecord<>(s, s.eventTsMs));
        LoopTypesPhase3ParityTest.Live out = new LoopTypesPhase3ParityTest.Live();
        out.results.addAll(h.extractOutputValues());
        ConcurrentLinkedQueue<StreamRecord<String>> side = h.getSideOutput(CplmResponseAnalysisJob.ResponseProcessFunction.EVIDENCE);
        if (side != null) for (StreamRecord<String> r : side) out.evidence.add(r.getValue());
        h.close();
        return out;
    }

    static List<String> replay(List<LoopHealthContextRecord> health) {
        BoundedResponseReplay r = new BoundedResponseReplay(ResponseJobConfig.fromArgs(LoopTypesPhase3ParityTest.NO_FIT_BUDGET), "LIVE", "")
                .withHealth(health == null ? null : HealthTimeline.of(health));
        List<String> out = new ArrayList<>();
        for (CplmNormalizedSample s : LoopSim.standalone(L1, SECONDS)) for (BoundedResponseReplay.Event e : r.onSample(s)) out.add(e.result.toJson());
        return out;
    }

    private static List<String> withoutWatchNote(List<String> json) throws Exception {
        List<String> out = new ArrayList<>();
        for (String j : json) {
            ObjectNode n = (ObjectNode) M.readTree(j);
            n.remove("health_watch_note");
            out.add(M.writeValueAsString(n));
        }
        return out;
    }

    /** event_id | evaluation_state | health_exclusions | health_watch_note per result: what health decided. */
    private static List<String> decisions(List<String> json) throws Exception {
        List<String> out = new ArrayList<>();
        for (String j : json) {
            JsonNode n = M.readTree(j);
            out.add(n.path("event_id").asText() + "|" + n.path("evaluation_state").asText() + "|" + n.path("health_exclusions")
                    + "|" + n.path("health_watch_note").asText(""));
        }
        return out;
    }

    @Test
    public void noHealthOrHealthyDevicesChangeNothing() throws Exception {
        for (List<LoopHealthContextRecord> h : java.util.Arrays.asList(new ArrayList<LoopHealthContextRecord>(), healthy(true))) {
            LoopTypesPhase3ParityTest.Live l = live(h);
            assertEquals(LoopTypesPhase3ParityTest.LIVE_RESULTS_SHA256, LoopTypesPhase3ParityTest.digest(l.results));
            assertEquals(LoopTypesPhase3ParityTest.LIVE_EVIDENCE_SHA256, LoopTypesPhase3ParityTest.digest(l.evidence));
        }
        assertEquals(LoopTypesPhase3ParityTest.REPLAY_RESULTS_SHA256, LoopTypesPhase3ParityTest.digest(replay(healthy(true))));
    }

    @Test
    public void enforcedFunctionCheckCensorsTheEventAndTheReplayAgrees() throws Exception {
        LoopTypesPhase3ParityTest.Live l = live(pvFault(true, "C", FAULT_FROM, FAULT_TO));
        int censored = 0;
        for (String j : l.results) {
            JsonNode n = M.readTree(j);
            if (n.path("health_exclusions").size() == 0) continue;
            censored++;
            assertEquals("PV_FUNCTION_CHECK:TT-1", n.path("health_exclusions").get(0).asText());
            assertTrue("censored HEALTH_INELIGIBLE", j.contains("HEALTH_INELIGIBLE"));
            assertFalse("no model learned", "ACCEPTED".equals(n.path("model_state").asText()));
            assertFalse("no watch note under ENFORCE", n.has("health_watch_note"));
        }
        assertEquals("the event over the fault, and only it", 1, censored);
        // the event before the fault is untouched
        LoopTypesPhase3ParityTest.Live base = live(new ArrayList<>());
        assertEquals(LoopTypesPhase3ParityTest.digest(base.results.subList(0, 1)), LoopTypesPhase3ParityTest.digest(l.results.subList(0, 1)));
        // response recalculation decides the same events the same way
        assertEquals(decisions(l.results), decisions(replay(pvFault(true, "C", FAULT_FROM, FAULT_TO))));
    }

    /** A positioner fault is H2 policy: under WATCH only a note says the event would have been excluded. */
    @Test
    public void watchOnlyNotesWhatWouldBeExcluded() throws Exception {
        LoopBindings lb = pvVp(false);
        List<LoopHealthContextRecord> vpFault = list(lane(lb, 0, interval("TT-1", "OK", T0, null), T0),
                lane(lb, 1, interval("ZV-1", "OK", T0, FAULT_FROM), T0), lane(lb, 1, interval("ZV-1", "F", FAULT_FROM, FAULT_TO), FAULT_FROM),
                lane(lb, 1, interval("ZV-1", "OK", FAULT_TO, null), FAULT_TO));
        LoopTypesPhase3ParityTest.Live l = live(vpFault);
        int noted = 0;
        for (String j : l.results) {
            JsonNode n = M.readTree(j);
            assertEquals(0, n.path("health_exclusions").size());
            if (n.has("health_watch_note")) {
                noted++;
                assertEquals("WOULD_EXCLUDE:POSITIONER_INVALID:ZV-1", n.path("health_watch_note").asText());
            }
        }
        assertEquals(1, noted);
        assertEquals(LoopTypesPhase3ParityTest.LIVE_RESULTS_SHA256, LoopTypesPhase3ParityTest.digest(withoutWatchNote(l.results)));
        assertEquals(LoopTypesPhase3ParityTest.LIVE_EVIDENCE_SHA256, LoopTypesPhase3ParityTest.digest(l.evidence));
    }

    /**
     * R02 12.3 (CHG-410, H4/H10): an F or a function check on the used PV keeps its event from teaching a model in WATCH
     * too - watching validates new policy, it never lets unusable or simulated data teach a model.
     */
    @Test
    public void watchOnlyStillCensorsAnEventOverAnUnusablePv() throws Exception {
        LoopTypesPhase3ParityTest.Live base = live(new ArrayList<>());
        for (String state : new String[]{"F", "C"}) {
            LoopTypesPhase3ParityTest.Live l = live(pvFault(false, state, FAULT_FROM, FAULT_TO));
            int censored = 0;
            for (String j : l.results) {
                JsonNode n = M.readTree(j);
                if (n.path("health_exclusions").size() == 0) continue;
                censored++;
                assertEquals(("F".equals(state) ? "PV_MEASUREMENT_INVALID:" : "PV_FUNCTION_CHECK:") + "TT-1",
                        n.path("health_exclusions").get(0).asText());
                assertFalse("no model learned", "ACCEPTED".equals(n.path("model_state").asText()));
            }
            assertEquals(state, 1, censored);
            assertEquals(LoopTypesPhase3ParityTest.digest(base.results.subList(0, 1)), LoopTypesPhase3ParityTest.digest(l.results.subList(0, 1)));
            assertEquals(decisions(l.results), decisions(replay(pvFault(false, state, FAULT_FROM, FAULT_TO))));
        }
    }

    /** CHG-414 (H10): no share rule - ten seconds of F on the used PV censor the event that holds them, and only it. */
    @Test
    public void aShortFaultOnThePvCensorsOnlyTheEventThatHoldsIt() throws Exception {
        LoopTypesPhase3ParityTest.Live base = live(new ArrayList<>());
        LoopTypesPhase3ParityTest.Live l = live(pvFault(true, "F", FAULT_FROM, FAULT_FROM + 10_000L));
        int censored = 0;
        for (String j : l.results) if (M.readTree(j).path("health_exclusions").size() > 0) censored++;
        assertEquals(1, censored);
        assertEquals(LoopTypesPhase3ParityTest.digest(base.results.subList(0, 1)), LoopTypesPhase3ParityTest.digest(l.results.subList(0, 1)));
    }

    @Test
    public void judgeNamesThePvThenTheOwnPositionerAndNeverAPartner() {
        long from = T0 + 1000_000L, to = T0 + 2000_000L;
        LoopBindings lb = bindings(L1, of(binding("pv", "PV", "PRIMARY", "TT-1", T0, null, null),
                binding("vp", "VP", "PRIMARY", "ZV-1", T0, null, null),
                binding("pp", "PARTNER_PV", "DEPENDENCY", "TT-9", T0, null, "TIC20403")), HealthModes.ENFORCE, T0);
        HealthTimeline positioner = HealthTimeline.of(list(lane(lb, 0, interval("TT-1", "OK", T0, null), T0),
                lane(lb, 1, interval("ZV-1", "F", T0, null), T0), lane(lb, 2, interval("TT-9", "OK", T0, null), T0)));
        ResponseHealthGate.Decision d = ResponseHealthGate.judge(positioner, from, to);
        assertNotNull(d);
        assertTrue(d.enforced);
        assertEquals("POSITIONER_INVALID:ZV-1", d.reason);

        HealthTimeline partner = HealthTimeline.of(list(lane(lb, 0, interval("TT-1", "OK", T0, null), T0),
                lane(lb, 1, interval("ZV-1", "OK", T0, null), T0), lane(lb, 2, interval("TT-9", "F", T0, null), T0)));
        assertNull("a partner's device limits, it does not block", ResponseHealthGate.judge(partner, from, to));
        assertNull("no health", ResponseHealthGate.judge(null, from, to));

        HealthTimeline both = HealthTimeline.of(list(lane(lb, 0, interval("TT-1", "C", T0, null), T0),
                lane(lb, 1, interval("ZV-1", "F", T0, null), T0)));
        assertEquals("the PV is named first", "PV_FUNCTION_CHECK:TT-1",
                ResponseHealthGate.judge(both, from, to).reason);
    }
}
