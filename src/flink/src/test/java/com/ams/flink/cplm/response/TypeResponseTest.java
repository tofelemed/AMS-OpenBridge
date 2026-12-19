package com.ams.flink.cplm.response;

import com.ams.flink.cplm.CplmLoopStructure;
import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.response.cascade.TypeHoldout;
import com.ams.flink.cplm.response.cascade.TypeResponseContext;
import com.ams.flink.cplm.structure.MemberSignals;
import org.apache.flink.api.common.typeinfo.TypeInformation;
import org.apache.flink.api.java.typeutils.PojoTypeInfo;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.junit.Test;

import java.util.List;

import static com.ams.flink.cplm.response.LoopTypesPhase3ParityTest.digest;
import static com.ams.flink.cplm.response.LoopTypesPhase3ParityTest.live;
import static com.ams.flink.cplm.response.LoopTypesPhase3ParityTest.replay;
import static com.ams.flink.cplm.response.TypeResponseSim.censor;
import static com.ams.flink.cplm.response.TypeResponseSim.eventType;
import static com.ams.flink.cplm.response.TypeResponseSim.parse;
import static com.ams.flink.cplm.response.TypeResponseSim.structure;
import static com.ams.flink.cplm.response.TypeResponseSim.withSignal;
import static com.ams.flink.cplm.response.TypeResponseSim.withStructure;
import static com.ams.flink.cplm.response.TypeResponseSim.withoutStamp;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

/**
 * CHG-365 (loop types Phase 5, item 5.6) through the real live operator (and the bounded replay): the ratio slave's inner model
 * with CAS captured as a remote-reference step, the override candidate captured only while selected, the feedforward loop's
 * events censored when the feedforward part moved; without the member signals each kind gives today's results plus its stamp.
 * Split range: {@link TypeResponseSplitTest}.
 */
public class TypeResponseTest {
    static final String L = "FIC20401";
    static final int SECONDS = 2 * 3600;

    static List<CplmNormalizedSample> standalone() {
        return LoopSim.standalone(L, SECONDS);
    }

    private static String today;

    /** The standalone loop's live results, the reference every "as today" case is compared with (computed once). */
    static synchronized String todayDigest() throws Exception {
        if (today == null) today = digest(live(standalone()).results);
        return today;
    }

    @Test
    public void aRatioSlaveInCasCapturesRemoteReferenceSteps() throws Exception {
        CplmLoopStructure st = structure("RATIO", "RATIO_SLAVE", m -> m.ratio = 2.0);
        List<CplmNormalizedSample> in = withStructure(standalone(), st);
        for (CplmNormalizedSample s : in) if ("AUT".equals(s.mode)) s.mode = "CAS";
        List<JsonNode> r = parse(live(in).results);
        assertFalse("CAS is the ratio slave's normal mode: captured", r.isEmpty());
        boolean remoteStep = false;
        for (JsonNode x : r) {
            JsonNode c = x.path("structure");
            assertEquals("structure-response/v1", c.path("method_id").asText());
            assertEquals("RATIO", c.path("kind").asText());
            assertEquals("RATIO_SLAVE", c.path("role").asText());
            assertEquals("INNER", c.path("model").asText());
            assertEquals("OWN_OUTPUT", c.path("input").asText());
            assertEquals("REMOTE", c.path("reference").asText());
            assertEquals("CAS", c.path("own_mode_at_start").asText());
            assertTrue(x.path("cascade").isMissingNode());
            assertFalse("a CAS set-point step is no local servo step", "SERVO_STEP".equals(eventType(x)));
            remoteStep |= "CASCADE_SP_STEP".equals(eventType(x));
        }
        assertTrue("a set-point step in CAS is a remote-reference step", remoteStep);

        // the same samples without the structure: CAS is not a capture mode of the job (AUT): nothing
        List<CplmNormalizedSample> alone = standalone();
        for (CplmNormalizedSample s : alone) if ("AUT".equals(s.mode)) s.mode = "CAS";
        assertTrue(live(alone).results.isEmpty());
    }

    @Test
    public void aRatioSlaveInAutIsTodayPlusItsStamp() throws Exception {
        List<String> r = live(withStructure(standalone(), structure("RATIO", "RATIO_SLAVE", null))).results;
        assertEquals(todayDigest(), digest(withoutStamp(r)));
        for (JsonNode x : parse(r)) {
            assertEquals("LOCAL", x.path("structure").path("reference").asText());
            assertEquals("SERVO_STEP or INPUT_TEST as today", false, "CASCADE_SP_STEP".equals(eventType(x)));
        }
    }

    @Test
    public void anOverrideCandidateNeverSelectedCapturesNothing() throws Exception {
        CplmLoopStructure st = structure("OVERRIDE", "CANDIDATE", m -> m.selector = "LOW");
        List<CplmNormalizedSample> in = withSignal(withStructure(standalone(), st), MemberSignals.SEL, t -> 0.0);
        assertTrue("not selected: no event", live(in).results.isEmpty());
    }

    @Test
    public void anOverrideCandidateDeselectedMidEventIsCensoredNotSelected() throws Exception {
        // the SP step at 600 s opens an event at about 630 s; the other controller takes over from 700 s to 760 s
        CplmLoopStructure st = structure("OVERRIDE", "CANDIDATE", m -> m.selector = "LOW");
        List<CplmNormalizedSample> in = withSignal(withStructure(standalone(), st), MemberSignals.SEL,
                t -> t >= 700 && t < 760 ? 0.0 : 1.0);
        List<JsonNode> r = parse(live(in).results);
        assertFalse(r.isEmpty());
        JsonNode first = r.get(0);
        assertEquals("NOT_SELECTED", censor(first));
        assertEquals("CENSORED", first.path("evaluation_state").asText());
        JsonNode c = first.path("structure");
        assertEquals("OVERRIDE", c.path("kind").asText());
        assertEquals("LOW", c.path("selector").asText());
        assertTrue("one sample of the event was not selected", c.path("selected_share").asDouble() < 1.0);
        for (int i = 1; i < r.size(); i++) {
            if (!"NOT_SELECTED".equals(censor(r.get(i)))) assertEquals(1.0, r.get(i).path("structure").path("selected_share").asDouble(), 0);
        }
    }

    @Test
    public void anOverrideCandidateWithoutTheFlagIsTodayPlusItsStamp() throws Exception {
        List<String> r = live(withStructure(standalone(), structure("OVERRIDE", "CANDIDATE", null))).results;
        assertEquals(todayDigest(), digest(withoutStamp(r)));
        for (JsonNode x : parse(r)) {
            assertEquals("SELECTED_SIGNAL_MISSING", x.path("structure").path("reason").asText());
            assertTrue(x.path("structure").path("selected_share").isNull());
        }
        // selected throughout: today's results as well
        List<CplmNormalizedSample> sel = withSignal(withStructure(standalone(), structure("OVERRIDE", "CANDIDATE", null)), MemberSignals.SEL, t -> 1.0);
        assertEquals(todayDigest(), digest(withoutStamp(live(sel).results)));
    }

    @Test
    public void aMovingFeedforwardCensorsTheEvent() throws Exception {
        // the feedforward part swings +-1 % of output (2 pp peak to peak, band 0.5 pp) with a 5 min period
        CplmLoopStructure st = structure("FEEDFORWARD", "SLAVE", null);
        List<CplmNormalizedSample> in = withSignal(withStructure(standalone(), st), MemberSignals.FF,
                t -> 10 + Math.sin(2 * Math.PI * t / 300.0));
        List<JsonNode> r = parse(live(in).results);
        assertFalse(r.isEmpty());
        boolean moved = false;
        for (JsonNode x : r) {
            assertEquals("no event modelled while the feedforward moved", "CENSORED", x.path("evaluation_state").asText());
            JsonNode c = x.path("structure");
            assertEquals("FEEDFORWARD", c.path("kind").asText());
            assertTrue(c.path("ff_moved").asBoolean());
            assertTrue(c.path("ff_range_pp").asDouble() > 0.5);
            assertEquals(0.5, c.path("ff_band_pp").asDouble(), 0);
            moved |= "FEEDFORWARD_MOVED".equals(censor(x));
        }
        assertTrue(moved);
    }

    @Test
    public void aQuietOrSwitchedOffFeedforwardIsModelledAsToday() throws Exception {
        CplmLoopStructure st = structure("FEEDFORWARD", "SLAVE", null);
        List<String> quiet = live(withSignal(withStructure(standalone(), st), MemberSignals.FF, t -> 10 + 0.1 * Math.sin(t / 50.0))).results;
        assertEquals("quiet: today's results", todayDigest(), digest(withoutStamp(quiet)));
        for (JsonNode x : parse(quiet)) {
            assertFalse(x.path("structure").path("ff_moved").asBoolean());
            assertTrue(x.path("structure").path("ff_range_pp").asDouble() <= 0.5);
        }
        // the same swinging signal as above, but the feedforward is switched off (ff_on 0): its part is 0
        List<CplmNormalizedSample> off = withSignal(withStructure(standalone(), st), MemberSignals.FF, t -> 10 + Math.sin(2 * Math.PI * t / 300.0));
        withSignal(off, MemberSignals.FF_ON, t -> 0.0);
        assertEquals("switched off: today's results", todayDigest(), digest(withoutStamp(live(off).results)));
        // no feedforward signal at all: as today, with the reason on the stamp
        List<String> none = live(withStructure(standalone(), st)).results;
        assertEquals(todayDigest(), digest(withoutStamp(none)));
        for (JsonNode x : parse(none)) assertEquals("FEEDFORWARD_SIGNAL_MISSING", x.path("structure").path("reason").asText());
    }

    @Test
    public void theReplayDecidesAsLive() throws Exception {
        CplmLoopStructure st = structure("OVERRIDE", "CANDIDATE", null);
        List<JsonNode> l = parse(live(withSignal(withStructure(standalone(), st), MemberSignals.SEL, t -> t >= 700 && t < 760 ? 0.0 : 1.0)).results);
        List<JsonNode> r = parse(replay(withSignal(withStructure(standalone(), st), MemberSignals.SEL, t -> t >= 700 && t < 760 ? 0.0 : 1.0)));
        assertEquals(l.size(), r.size());
        for (int i = 0; i < l.size(); i++) {
            assertEquals(l.get(i).path("event_id"), r.get(i).path("event_id"));
            assertEquals(censor(l.get(i)), censor(r.get(i)));
            assertEquals(l.get(i).path("structure"), r.get(i).path("structure"));
        }
    }

    @Test
    public void aRoleConfirmedUnderAnOpenEventCensorsIt() throws Exception {
        List<CplmNormalizedSample> in = standalone();
        CplmLoopStructure st = structure("RATIO", "RATIO_SLAVE", null);
        for (CplmNormalizedSample s : in) if (s.eventTsMs >= LoopSim.T0_MS + 700_000) s.loopStructure = st;
        List<JsonNode> r = parse(live(in).results);
        assertEquals("CONTEXT_CHANGED", censor(r.get(0)));
        assertTrue("it ran under the standalone rule: no stamp", r.get(0).path("structure").isMissingNode());
        for (int i = 1; i < r.size(); i++) assertEquals("RATIO", r.get(i).path("structure").path("kind").asText());
    }

    @Test
    public void theNewStateIsPojo() {
        assertTrue(TypeInformation.of(TypeResponseContext.class) instanceof PojoTypeInfo);
        assertTrue(TypeInformation.of(TypeHoldout.class) instanceof PojoTypeInfo);
    }
}
