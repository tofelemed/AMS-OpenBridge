package com.ams.flink.cplm;

import org.apache.flink.api.common.ExecutionConfig;
import org.apache.flink.api.common.typeinfo.TypeInformation;
import org.apache.flink.api.common.typeutils.TypeSerializer;
import org.apache.flink.api.common.typeutils.TypeSerializerSchemaCompatibility;
import org.apache.flink.api.common.typeutils.TypeSerializerSnapshot;
import org.apache.flink.api.java.typeutils.PojoField;
import org.apache.flink.api.java.typeutils.PojoTypeInfo;
import org.apache.flink.api.java.typeutils.runtime.PojoSerializer;
import org.apache.flink.core.memory.DataInputDeserializer;
import org.apache.flink.core.memory.DataOutputSerializer;
import org.apache.flink.streaming.api.operators.co.CoBroadcastWithNonKeyedOperator;
import org.apache.flink.streaming.util.BroadcastOperatorTestHarness;
import org.junit.Test;

import java.lang.reflect.Field;
import java.time.Instant;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.HashSet;
import java.util.List;
import java.util.Set;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

/**
 * CHG-264..CHG-272, the parity rule: a loop in no cascade gets byte-identical Long and Fusion output (verdicts, gates,
 * hashes, run ids) whatever structure it carries that is not a confirmed cascade; the fan-out adds cascade partners
 * without touching G13's configured peers; and a Phase 1 savepoint (Membership without the scale fields) restores.
 */
public class LoopTypesPhase2ParityTest {
    private static final String L1 = "FIC10401";
    private static final long GRID = 120_000L;
    private static final long T0 = Instant.parse("2026-11-20T00:00:00Z").toEpochMilli();
    private static final long MARK = T0 + 24 * 3_600_000L;

    private static List<CplmNormalizedSample> samples(CplmLoopStructure structure) {
        List<CplmNormalizedSample> out = new ArrayList<>();
        int i = 0;
        for (long ts = T0; ts < MARK; ts += GRID, i++) {
            CplmNormalizedSample s = new CplmNormalizedSample();
            s.loopId = L1; s.loopType = "FIC"; s.site = "hdpe"; s.gridSeconds = (int) (GRID / 1000);
            s.eventTsMs = ts; s.ingestTsMs = ts + 300; s.sp = 50;
            s.pv = 50 + Math.sin(i * 2 * Math.PI / 15.0) * 4;
            s.op = 40 + Math.sin(i * 2 * Math.PI / 15.0 + 0.8) * 3;
            s.mode = i % 97 == 5 ? "MAN" : "AUTO"; s.quality = "GOOD";
            s.configuredPeers = Arrays.asList("P1");
            s.relationshipRevision = 3;
            s.loopStructure = structure;
            out.add(s);
        }
        return out;
    }

    /** Long JSON then fused JSON of every slice, through the same calls the live jobs make. */
    private static List<String> outputs(CplmLoopStructure structure) {
        List<String> out = new ArrayList<>();
        for (CplmLongDiagnosticsResult r : LongMarkCalculator.compute(L1, samples(structure), null, MARK, null, T0)) {
            String longJson = r.toJson();
            out.add(longJson);
            CplmLongDiagnosticsResult parsed = CplmLongDiagnosticsResult.fromJson(longJson);
            out.add(FusionStep.apply(parsed, new ArrayList<>(), null, null, null).result().toJson());
        }
        return out;
    }

    @Test
    public void aLoopInNoCascadeIsByteIdentical() {
        List<String> base = outputs(null);
        assertEquals("three slices, long + fused", 6, base.size());
        for (String j : base) {
            assertFalse(j.contains("\"cascade\""));
            assertFalse(j.contains("\"normal_mode\""));
        }
        String links = "{\"peers\":[\"P1\"],\"links\":[{\"loopId\":\"P1\",\"relType\":\"PEER\",\"direction\":\"OUT\"}]}";
        String split = "{\"version\":1,\"memberships\":[{\"structureId\":\"s1\",\"kind\":\"SPLIT_RANGE\",\"role\":\"VALVE_A\","
                + "\"partners\":[{\"loopId\":\"X\",\"role\":\"VALVE_B\"}]}]}";
        String ratio = "{\"version\":1,\"memberships\":[{\"structureId\":\"r1\",\"kind\":\"RATIO\",\"role\":\"RATIO_SLAVE\","
                + "\"partners\":[{\"loopId\":\"W\",\"role\":\"WILD\"}]}]}";
        List<CplmLoopStructure> variants = new ArrayList<>();
        variants.add(CplmLoopStructureParser.parse(L1, null, links));            // what every loop carries after Phase 1
        variants.add(CplmLoopStructureParser.parse(L1, split, links));
        variants.add(CplmLoopStructureParser.parse(L1, ratio, null));
        for (CplmLoopStructure v : variants) {
            assertTrue("parsed", v != null);
            assertNull(v.normalMode);
            List<String> out = outputs(v);
            // CHG-360 (loop types Phase 5): a ratio slave is now judged by its role; without its member signals it gains only
            // the `structure` object (signal_state MISSING) and every other byte stays as before
            boolean phase5 = v.memberships.length > 0 && "RATIO_SLAVE".equals(v.memberships[0].role);
            if (phase5) {
                for (String j : out) assertTrue("structure object", j.contains("\"structure\":{\"method_id\":\"structure-type/v1\""));
                out = withoutStructure(out);
            }
            assertEquals("structure " + Arrays.toString(v.memberships), base, out);
        }
    }

    /** The outputs with the Phase 5 {@code structure} object removed (parsed, removed, written back by the same mapper). */
    static List<String> withoutStructure(List<String> json) {
        List<String> out = new ArrayList<>();
        org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper m =
                new org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper();
        for (String j : json) {
            try {
                org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode n = m.readTree(j);
                ((org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode) n).remove("structure");
                out.add(m.writeValueAsString(n));
            } catch (Exception e) {
                throw new AssertionError(e);
            }
        }
        return out;
    }

    @Test
    public void aDeclaredNormalModeAddsOnlyItsTwoFields() {
        String orphanSlave = "{\"version\":1,\"normalMode\":\"CAS\",\"memberships\":[{\"structureId\":\"s9\",\"kind\":\"CASCADE\","
                + "\"role\":\"SLAVE\",\"partners\":[]}]}";
        CplmLoopStructure s = CplmLoopStructureParser.parse(L1, orphanSlave, null);
        assertTrue(s != null && "CAS".equals(s.normalMode));
        List<String> base = outputs(null), with = outputs(s);
        for (int k = 0; k < base.size(); k++) {
            String stripped = with.get(k).replaceAll(",\"normal_mode\":\"CAS\",\"normal_mode_pct\":(null|[0-9.Ee-]+)"
                            + ",\"normal_mode_detail\":(null|\\{[^{}]*\\{[^{}]*\\}[^{}]*\\})", "")
                    .replace("\"NOT_IN_NORMAL_MODE\",", "").replace(",\"NOT_IN_NORMAL_MODE\"", "");
            assertEquals("only normal_mode / normal_mode_pct and the note differ (" + k + ")", base.get(k), stripped);
            assertFalse("a slave with no master loop: no pair", with.get(k).contains("\"cascade\""));
        }
        // CHG-420 (R02 D10): AUTO is not CAS, but with no declared required duty there is no compliance note
        assertFalse(with.get(1).contains("NOT_IN_NORMAL_MODE"));
        assertTrue(with.get(1).contains("\"normal_mode_detail\":{\"basis\":\"SAMPLES\""));
    }

    // ── CHG-271: the fan-out ───────────────────────────────────────

    private static final String SLAVE = "{\"version\":1,\"normalMode\":\"CAS\",\"memberships\":[{\"structureId\":\"7f1c\",\"kind\":"
            + "\"CASCADE\",\"role\":\"SLAVE\",\"partners\":[{\"loopId\":\"TIC10403\",\"role\":\"MASTER\"}]}]}";
    private static final String MASTER = "{\"version\":1,\"normalMode\":\"AUT\",\"memberships\":[{\"structureId\":\"7f1c\",\"kind\":"
            + "\"CASCADE\",\"role\":\"MASTER\",\"partners\":[{\"loopId\":\"FIC10401\",\"role\":\"SLAVE\"}]}]}";

    private static String envelope(String loop, String evidence, String structure) {
        StringBuilder p = new StringBuilder("[{\"name\":\"cplm.loop.evidence\",\"value\":").append(quote(evidence)).append('}');
        if (structure != null) p.append(",{\"name\":\"cplm.loop.structure\",\"value\":").append(quote(structure)).append('}');
        return "{\"calcInstanceId\":\"" + loop + "\",\"parameters\":" + p.append(']') + "}";
    }

    private static String quote(String s) {
        return "\"" + s.replace("\\", "\\\\").replace("\"", "\\\"") + "\"";
    }

    private static List<CplmNormalizedSample> route(boolean withStructures, String loop) throws Exception {
        try (BroadcastOperatorTestHarness<CplmNormalizedSample, String, CplmNormalizedSample> h = new BroadcastOperatorTestHarness<>(
                new CoBroadcastWithNonKeyedOperator<>(new CplmPeerFanoutSupport.PeerFanoutFn(),
                        Collections.singletonList(CplmParameterSetBroadcastSupport.PROFILE_STATE)), 1, 1, 0)) {
            h.open();
            h.processBroadcastElement(envelope("FIC10401", "{\"peers\":[\"PIC2\"]}", withStructures ? SLAVE : null), 1);
            h.processBroadcastElement(envelope("TIC10403", "{\"peers\":[]}", withStructures ? MASTER : null), 2);
            h.processBroadcastElement(envelope("PIC2", "{\"peers\":[\"FIC10401\"]}", null), 3);
            CplmNormalizedSample s = new CplmNormalizedSample();
            s.loopId = loop;
            s.eventTsMs = 1000;
            h.processElement(s, 1000);
            return LivePathRig.drain(h);
        }
    }

    private static Set<String> copiesTo(List<CplmNormalizedSample> out) {
        Set<String> to = new HashSet<>();
        for (CplmNormalizedSample s : out) if (s.peerOfLoopId != null) to.add(s.peerOfLoopId);
        return to;
    }

    @Test
    public void cascadePartnersAreFannedOutNextToThePeers() throws Exception {
        List<CplmNormalizedSample> before = route(false, "FIC10401"), after = route(true, "FIC10401");
        assertEquals(Collections.singleton("PIC2"), copiesTo(before));
        assertEquals(new HashSet<>(Arrays.asList("PIC2", "TIC10403")), copiesTo(after));
        assertEquals("G13's configured peers do not change", before.get(0).configuredPeers, after.get(0).configuredPeers);
        assertEquals(Collections.singletonList("PIC2"), after.get(0).configuredPeers);
        assertEquals("the master's samples reach the slave", Collections.singleton("FIC10401"), copiesTo(route(true, "TIC10403")));
        assertTrue(copiesTo(route(false, "TIC10403")).isEmpty());
        assertEquals("a loop in no structure: as before", copiesTo(route(false, "PIC2")), copiesTo(route(true, "PIC2")));
    }

    // ── savepoint: a Phase 1 Membership (no scale fields) restores ──

    @Test
    @SuppressWarnings("unchecked")
    public void aMembershipSavedWithoutTheScaleFieldsRestores() throws Exception {
        Set<String> added = new HashSet<>(Arrays.asList("slaveSpLow", "slaveSpHigh", "masterOpLow", "masterOpHigh", "slaveOpLow", "slaveOpHigh"));
        ExecutionConfig config = new ExecutionConfig();
        PojoTypeInfo<CplmLoopStructure.Membership> pojo =
                (PojoTypeInfo<CplmLoopStructure.Membership>) TypeInformation.of(CplmLoopStructure.Membership.class);
        List<Field> fields = new ArrayList<>();
        List<TypeSerializer<?>> serializers = new ArrayList<>();
        for (int i = 0; i < pojo.getArity(); i++) {
            PojoField f = pojo.getPojoFieldAt(i);
            if (added.contains(f.getField().getName())) continue;
            fields.add(f.getField());
            serializers.add(f.getTypeInformation().createSerializer(config));
        }
        assertEquals(pojo.getArity() - 6, fields.size());
        PojoSerializer<CplmLoopStructure.Membership> old = new PojoSerializer<>(CplmLoopStructure.Membership.class,
                serializers.toArray(new TypeSerializer[0]), fields.toArray(new Field[0]), config);

        CplmLoopStructure.Membership saved = CplmLoopStructureParser.parse(L1, SLAVE, null).memberships[0];
        DataOutputSerializer bytes = new DataOutputSerializer(512);
        old.serialize(saved, bytes);
        DataOutputSerializer snap = new DataOutputSerializer(4096);
        TypeSerializerSnapshot.writeVersionedSnapshot(snap, old.snapshotConfiguration());
        TypeSerializerSnapshot<CplmLoopStructure.Membership> restoredSnap = TypeSerializerSnapshot.readVersionedSnapshot(
                new DataInputDeserializer(snap.getCopyOfBuffer()), getClass().getClassLoader());
        TypeSerializer<CplmLoopStructure.Membership> current = pojo.createSerializer(config);
        TypeSerializerSchemaCompatibility<CplmLoopStructure.Membership> compat = restoredSnap.resolveSchemaCompatibility(current);
        assertFalse("incompatible: " + compat, compat.isIncompatible());
        assertTrue(compat.isCompatibleAfterMigration() || compat.isCompatibleAsIs());

        CplmLoopStructure.Membership restored =
                restoredSnap.restoreSerializer().deserialize(new DataInputDeserializer(bytes.getCopyOfBuffer()));
        assertEquals("SLAVE", restored.role);
        assertEquals("TIC10403", restored.partners[0].loopId);
        assertNull(restored.slaveSpLow);
        restored.slaveSpLow = 0.0;
        restored.slaveSpHigh = 200.0;
        DataOutputSerializer again = new DataOutputSerializer(512);
        current.serialize(restored, again);
        CplmLoopStructure.Membership back = current.deserialize(new DataInputDeserializer(again.getCopyOfBuffer()));
        assertEquals(200.0, back.slaveSpHigh, 0.0);
        assertNull(back.masterOpLow);
    }
}
