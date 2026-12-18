package com.ams.flink.cplm;

import com.ams.flink.cplm.config.BackfillBundles;
import com.ams.flink.cplm.config.PropertyReaders;
import com.ams.flink.cplm.identity.ProfileHash;
import org.apache.flink.api.common.ExecutionConfig;
import org.apache.flink.api.common.typeinfo.TypeInformation;
import org.apache.flink.api.common.typeutils.TypeSerializer;
import org.apache.flink.api.common.typeutils.TypeSerializerSchemaCompatibility;
import org.apache.flink.api.common.typeutils.TypeSerializerSnapshot;
import org.apache.flink.api.java.typeutils.ObjectArrayTypeInfo;
import org.apache.flink.api.java.typeutils.PojoField;
import org.apache.flink.api.java.typeutils.PojoTypeInfo;
import org.apache.flink.api.java.typeutils.runtime.PojoSerializer;
import org.apache.flink.core.memory.DataInputDeserializer;
import org.apache.flink.core.memory.DataOutputSerializer;
import org.apache.flink.streaming.api.operators.co.CoBroadcastWithNonKeyedOperator;
import org.apache.flink.streaming.util.BroadcastOperatorTestHarness;
import org.junit.Test;

import java.lang.reflect.Field;
import java.lang.reflect.Modifier;
import java.util.ArrayList;
import java.util.Collections;
import java.util.List;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertSame;
import static org.junit.Assert.assertTrue;

/**
 * CHG-261: the loop structure rides the sample (profile join, copy(), peerCopy()), stays out of the profile and its hash,
 * and a sample written by the v2.10.3 build (no such field) restores from a savepoint.
 */
public class CplmLoopStructureSampleTest {
    private static final String BASE = "{\"loop_id\":\"FIC10401\",\"event_ts_ms\":1000,\"pv\":50,\"sp\":50,\"op\":40,\"mode\":\"CAS\","
            + "\"quality\":\"GOOD\",\"loop_type\":\"FLOW\",\"site\":\"hdpe\"}";

    private static CplmNormalizedSample sample() {
        return CplmNormalizedSample.fromJson(BASE);
    }

    private static CplmLoopStructure slave() {
        return CplmLoopStructureParser.parse("FIC10401", CplmLoopStructureParserTest.SLAVE, CplmLoopStructureParserTest.EVIDENCE_WITH_LINKS);
    }

    @Test
    public void copyCarriesEveryFieldIncludingTheStructure() throws Exception {
        CplmNormalizedSample s = sample();
        s.vp = 41.0; s.p = 40.0; s.i = 30.0; s.d = 1.0; s.ingestTsMs = 900; s.historical = true; s.isValid = true;
        s.invalidReason = "X"; s.assetUuid = "a-1"; s.dynamicClassOverride = "FAST_SELF_REG";
        s.resolvedProfile = CplmDynamicsParameterSetSupport.resolveDefault("FIC10401", "FLOW", null);
        s.peerOfLoopId = "PIC2"; s.configuredPeers = new ArrayList<>(List.of("PIC2")); s.relationshipRevision = 7;
        s.loopStructure = slave(); s.schemaVersion = "1.1"; s.bindingRevision = 3; s.gridSeconds = 1;
        CplmNormalizedSample c = s.copy();
        for (Field f : CplmNormalizedSample.class.getFields()) {
            if (Modifier.isStatic(f.getModifiers())) continue;
            Object v = f.get(s);
            boolean unset = v == null || Boolean.FALSE.equals(v) || (v instanceof Number && ((Number) v).doubleValue() == 0);
            if (!"roles".equals(f.getName())) assertFalse("the test sets " + f.getName() + " (a new field must be added to copy())", unset);
            assertEquals(f.getName(), v, f.get(c));
        }
        assertSame("the structure is shared, never mutated", s.loopStructure, c.loopStructure);
        c.configuredPeers.add("X");
        assertEquals("the lists are copied", 1, s.configuredPeers.size());
    }

    @Test
    public void aPeerCopyCarriesTheStructure() {
        CplmNormalizedSample s = sample();
        s.loopStructure = slave();
        CplmNormalizedSample c = s.peerCopy("PIC2");
        assertSame(s.loopStructure, c.loopStructure);
        assertEquals("PIC2", c.peerOfLoopId);
        assertNull("still no profile on a peer copy", c.resolvedProfile);
        assertNull(sample().peerCopy("PIC2").loopStructure);
    }

    @Test
    public void everyStructureClassIsAFlinkPojoWithoutKryo() {
        TypeInformation<CplmNormalizedSample> t = TypeInformation.of(CplmNormalizedSample.class);
        assertTrue(t instanceof PojoTypeInfo);
        PojoTypeInfo<CplmNormalizedSample> pojo = (PojoTypeInfo<CplmNormalizedSample>) t;
        TypeInformation<?> field = pojo.getTypeAt("loopStructure");
        assertTrue("loopStructure: " + field, field instanceof PojoTypeInfo);
        PojoTypeInfo<?> structure = (PojoTypeInfo<?>) field;
        for (String array : new String[]{"memberships", "links"}) {
            TypeInformation<?> a = structure.getTypeAt(array);
            assertTrue(array + ": " + a, a instanceof ObjectArrayTypeInfo);
            assertTrue(array + " component", ((ObjectArrayTypeInfo<?, ?>) a).getComponentInfo() instanceof PojoTypeInfo);
        }
        TypeInformation<?> partners = ((PojoTypeInfo<?>) ((ObjectArrayTypeInfo<?, ?>) structure.getTypeAt("memberships")).getComponentInfo())
                .getTypeAt("partners");
        assertTrue("partners component", ((ObjectArrayTypeInfo<?, ?>) partners).getComponentInfo() instanceof PojoTypeInfo);
    }

    /**
     * The Long job's rolling buffer (ListState of samples, POJO serializer) as the v2.10.3 jar wrote it: a serializer with
     * every field but loopStructure. Its snapshot, read back as a savepoint would be, resolves against this build's
     * serializer as compatible after migration (an added field), and its bytes restore with the field null.
     */
    @Test
    @SuppressWarnings("unchecked")
    public void aSampleSavedWithoutTheFieldRestores() throws Exception {
        ExecutionConfig config = new ExecutionConfig();
        PojoTypeInfo<CplmNormalizedSample> pojo = (PojoTypeInfo<CplmNormalizedSample>) TypeInformation.of(CplmNormalizedSample.class);
        List<Field> fields = new ArrayList<>();
        List<TypeSerializer<?>> serializers = new ArrayList<>();
        for (int i = 0; i < pojo.getArity(); i++) {
            PojoField f = pojo.getPojoFieldAt(i);
            if ("loopStructure".equals(f.getField().getName())) continue;
            fields.add(f.getField());
            serializers.add(f.getTypeInformation().createSerializer(config));
        }
        assertEquals(pojo.getArity() - 1, fields.size());
        PojoSerializer<CplmNormalizedSample> old = new PojoSerializer<>(CplmNormalizedSample.class,
                serializers.toArray(new TypeSerializer[0]), fields.toArray(new Field[0]), config);

        CplmNormalizedSample saved = sample();
        saved.configuredPeers = new ArrayList<>(List.of("PIC2"));
        DataOutputSerializer bytes = new DataOutputSerializer(512);
        old.serialize(saved, bytes);
        DataOutputSerializer snap = new DataOutputSerializer(4096);
        TypeSerializerSnapshot.writeVersionedSnapshot(snap, old.snapshotConfiguration());

        TypeSerializerSnapshot<CplmNormalizedSample> restoredSnap = TypeSerializerSnapshot.readVersionedSnapshot(
                new DataInputDeserializer(snap.getCopyOfBuffer()), getClass().getClassLoader());
        TypeSerializer<CplmNormalizedSample> current = pojo.createSerializer(config);
        TypeSerializerSchemaCompatibility<CplmNormalizedSample> compat = restoredSnap.resolveSchemaCompatibility(current);
        assertFalse("incompatible: " + compat, compat.isIncompatible());
        assertTrue("an added field migrates: " + compat, compat.isCompatibleAfterMigration() || compat.isCompatibleAsIs());

        CplmNormalizedSample restored = restoredSnap.restoreSerializer().deserialize(new DataInputDeserializer(bytes.getCopyOfBuffer()));
        assertEquals("FIC10401", restored.loopId);
        assertEquals("CAS", restored.mode);
        assertEquals(List.of("PIC2"), restored.configuredPeers);
        assertNull(restored.loopStructure);

        // and this build writes and reads it with the structure
        restored.loopStructure = slave();
        DataOutputSerializer again = new DataOutputSerializer(1024);
        current.serialize(restored, again);
        CplmNormalizedSample back = current.deserialize(new DataInputDeserializer(again.getCopyOfBuffer()));
        assertEquals("SLAVE", back.loopStructure.memberships[0].role);
        assertEquals("TIC10403", back.loopStructure.memberships[0].partners[0].loopId);
        assertEquals("UPSTREAM_OF", back.loopStructure.links[0].relType);
    }

    private static BroadcastOperatorTestHarness<CplmNormalizedSample, String, CplmNormalizedSample> join() throws Exception {
        BroadcastOperatorTestHarness<CplmNormalizedSample, String, CplmNormalizedSample> h = new BroadcastOperatorTestHarness<>(
                new CoBroadcastWithNonKeyedOperator<>(
                        new CplmParameterSetBroadcastSupport.SampleProfileBroadcastFn(LivePathRig.cfg(PropertyReaders.LONG, "hdpe", BackfillBundles.KEY)),
                        Collections.singletonList(CplmParameterSetBroadcastSupport.PROFILE_STATE)),
                1, 1, 0);
        h.open();
        return h;
    }

    private static String envelope(String loopId, String structure) {
        StringBuilder p = new StringBuilder("[{\"name\":\"cplm.loop.evidence\",\"value\":")
                .append(quote(CplmLoopStructureParserTest.EVIDENCE_WITH_LINKS)).append('}');
        p.append(",{\"name\":\"cplm.loop.engineering\",\"value\":").append(quote("{\"pvEngMin\":0,\"pvEngMax\":200}")).append('}');
        if (structure != null) p.append(",{\"name\":\"cplm.loop.structure\",\"value\":").append(quote(structure)).append('}');
        return "{\"calcInstanceId\":\"" + loopId + "\",\"parameters\":" + p.append(']') + "}";
    }

    private static String quote(String s) {
        return "\"" + s.replace("\\", "\\\\").replace("\"", "\\\"") + "\"";
    }

    private static CplmNormalizedSample stamp(BroadcastOperatorTestHarness<CplmNormalizedSample, String, CplmNormalizedSample> h, long ts)
            throws Exception {
        CplmNormalizedSample s = sample();
        s.eventTsMs = ts;
        h.processElement(s, ts);
        List<CplmNormalizedSample> out = LivePathRig.drain(h);
        assertEquals(1, out.size());
        return out.get(0);
    }

    /** The live profile join stamps it, an explicit empty value clears it, a bad one is skipped; the profile hash never moves. */
    @Test
    public void theProfileJoinStampsItAndNoHashMoves() throws Exception {
        try (BroadcastOperatorTestHarness<CplmNormalizedSample, String, CplmNormalizedSample> h = join()) {
            h.processBroadcastElement(envelope("FIC10401", null), 1);           // today's envelope: no structure parameter
            CplmNormalizedSample before = stamp(h, 1000);
            assertNotNull("the links alone ride along", before.loopStructure);
            assertEquals(0, before.loopStructure.memberships.length);
            String hashBefore = ProfileHash.of(before.resolvedProfile);

            h.processBroadcastElement(envelope("FIC10401", CplmLoopStructureParserTest.SLAVE), 2);
            CplmNormalizedSample with = stamp(h, 2000);
            assertEquals("SLAVE", with.loopStructure.memberships[0].role);
            assertEquals("CAS", with.loopStructure.normalMode);
            assertEquals("the structure is not in the profile hash", hashBefore, ProfileHash.of(with.resolvedProfile));
            // (the harness copies each output record through the serializer, as Flink does between operators)
            assertEquals("SLAVE", stamp(h, 3000).loopStructure.memberships[0].role);

            h.processBroadcastElement(envelope("FIC10401", ""), 3);              // the loop left its structure
            CplmNormalizedSample cleared = stamp(h, 4000);
            assertEquals(0, cleared.loopStructure.memberships.length);
            assertNull(cleared.loopStructure.normalMode);
            assertEquals(hashBefore, ProfileHash.of(cleared.resolvedProfile));

            h.processBroadcastElement(envelope("FIC10401", "{broken"), 4);       // malformed: skipped, the loop keeps running
            CplmNormalizedSample bad = stamp(h, 5000);
            assertTrue(bad.isValid);
            assertEquals(0, bad.loopStructure.memberships.length);
            assertEquals(hashBefore, ProfileHash.of(bad.resolvedProfile));
        }
    }
}
