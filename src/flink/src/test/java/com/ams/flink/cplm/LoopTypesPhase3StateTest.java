package com.ams.flink.cplm;

import com.ams.flink.cplm.response.ResponseCapture;
import com.ams.flink.cplm.response.cascade.CascadeResponseContext;
import com.ams.flink.cplm.response.cascade.PairModelNote;
import com.ams.flink.cplm.response.cascade.PairResponseFunction;
import com.ams.flink.cplm.response.cascade.PartnerTrack;
import com.ams.flink.cplm.response.event.CaptureStateMachine;
import com.ams.flink.cplm.response.event.ResponseEvent;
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
import org.junit.Test;

import java.lang.reflect.Field;
import java.lang.reflect.Modifier;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.HashSet;
import java.util.List;
import java.util.Set;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

/**
 * Loop types Phase 3 (CHG-290..CHG-296), savepoints and restarts:
 * <ul>
 *   <li>the one changed state class, {@link CplmLoopStructure.Membership} (Long and Short buffers), restores from a Phase 2
 *       savepoint (no speed-ratio fields) and from a Phase 1 one (no scale fields either) by POJO schema evolution; the plant
 *       v2.10.3 savepoint has no loopStructure at all ({@code CplmLoopStructureSampleTest} proves that one);</li>
 *   <li>the Response job's new keyed state classes are POJOs (no Kryo), so later fields can be added the same way;</li>
 *   <li>the Response job's existing Kryo-serialised capture state has exactly the fields it had before Phase 3 (Phase 3 adds
 *       none), so its state layout is unchanged - even though the runbook resubmits that job without state.</li>
 * </ul>
 */
public class LoopTypesPhase3StateTest {
    static final String MASTER = "{\"version\":1,\"normalMode\":\"AUT\",\"memberships\":[{\"structureId\":\"7f1c\",\"kind\":\"CASCADE\","
            + "\"role\":\"MASTER\",\"outputDrives\":\"SLAVE_SP\",\"speedRatio\":{\"value\":5.5,\"state\":\"GOOD\",\"atMs\":7},"
            + "\"partners\":[{\"loopId\":\"FIC1\",\"role\":\"SLAVE\"}]}]}";

    @SuppressWarnings("unchecked")
    static CplmLoopStructure.Membership restoreWithout(Set<String> missing, CplmLoopStructure.Membership saved) throws Exception {
        ExecutionConfig config = new ExecutionConfig();
        PojoTypeInfo<CplmLoopStructure.Membership> pojo =
                (PojoTypeInfo<CplmLoopStructure.Membership>) TypeInformation.of(CplmLoopStructure.Membership.class);
        List<Field> fields = new ArrayList<>();
        List<TypeSerializer<?>> serializers = new ArrayList<>();
        for (int i = 0; i < pojo.getArity(); i++) {
            PojoField f = pojo.getPojoFieldAt(i);
            if (missing.contains(f.getField().getName())) continue;
            fields.add(f.getField());
            serializers.add(f.getTypeInformation().createSerializer(config));
        }
        assertEquals(pojo.getArity() - missing.size(), fields.size());
        PojoSerializer<CplmLoopStructure.Membership> old = new PojoSerializer<>(CplmLoopStructure.Membership.class,
                serializers.toArray(new TypeSerializer[0]), fields.toArray(new Field[0]), config);
        DataOutputSerializer bytes = new DataOutputSerializer(512);
        old.serialize(saved, bytes);
        DataOutputSerializer snap = new DataOutputSerializer(4096);
        TypeSerializerSnapshot.writeVersionedSnapshot(snap, old.snapshotConfiguration());
        TypeSerializerSnapshot<CplmLoopStructure.Membership> restoredSnap = TypeSerializerSnapshot.readVersionedSnapshot(
                new DataInputDeserializer(snap.getCopyOfBuffer()), LoopTypesPhase3StateTest.class.getClassLoader());
        TypeSerializerSchemaCompatibility<CplmLoopStructure.Membership> compat = restoredSnap.resolveSchemaCompatibility(pojo.createSerializer(config));
        assertFalse("incompatible: " + compat, compat.isIncompatible());
        return restoredSnap.restoreSerializer().deserialize(new DataInputDeserializer(bytes.getCopyOfBuffer()));
    }

    static final Set<String> SPEED = new HashSet<>(Arrays.asList("speedRatio", "speedRatioState", "speedRatioReason", "speedRatioAtMs"));
    static final Set<String> SCALES = new HashSet<>(Arrays.asList("slaveSpLow", "slaveSpHigh", "masterOpLow", "masterOpHigh", "slaveOpLow", "slaveOpHigh"));

    @Test
    public void aPhase2MembershipRestoresWithoutTheSpeedRatio() throws Exception {
        CplmLoopStructure.Membership saved = CplmLoopStructureParser.parse("TIC1", MASTER, null).memberships[0];
        saved.slaveSpLow = 0.0;
        saved.slaveSpHigh = 200.0;
        assertEquals(5.5, saved.speedRatio, 0);
        CplmLoopStructure.Membership r = restoreWithout(SPEED, saved);
        assertEquals("MASTER", r.role);
        assertEquals("FIC1", r.partners[0].loopId);
        assertEquals(200.0, r.slaveSpHigh, 0);
        assertNull(r.speedRatio);
        assertNull(r.speedRatioState);
        assertNull(r.speedRatioAtMs);
    }

    @Test
    public void aPhase1MembershipRestoresWithoutScalesAndSpeedRatio() throws Exception {
        Set<String> missing = new HashSet<>(SPEED);
        missing.addAll(SCALES);
        CplmLoopStructure.Membership r = restoreWithout(missing, CplmLoopStructureParser.parse("TIC1", MASTER, null).memberships[0]);
        assertEquals("CASCADE", r.kind);
        assertNull(r.slaveSpLow);
        assertNull(r.speedRatioState);
    }

    @Test
    public void theNewResponseStateIsPojo() {
        for (Class<?> c : new Class<?>[] {PartnerTrack.class, CascadeResponseContext.class, PairModelNote.class, PairResponseFunction.Slot.class}) {
            assertTrue(c.getSimpleName(), TypeInformation.of(c) instanceof PojoTypeInfo);
        }
    }

    @Test
    public void aPartnerTrackRoundTrips() throws Exception {
        PartnerTrack t = new PartnerTrack();
        CplmNormalizedSample s = new CplmNormalizedSample();
        s.loopId = "FIC1";
        s.eventTsMs = 5_000;
        s.mode = "CAS";
        s.sp = 41.5;
        t.add(s);
        TypeSerializer<PartnerTrack> ser = TypeInformation.of(PartnerTrack.class).createSerializer(new ExecutionConfig());
        DataOutputSerializer out = new DataOutputSerializer(256);
        ser.serialize(t, out);
        PartnerTrack back = ser.deserialize(new DataInputDeserializer(out.getCopyOfBuffer()));
        assertEquals("CAS", back.modeAt("FIC1", 6_000));
        assertEquals(41.5, back.sp[0], 0);
    }

    static List<String> fields(Class<?> c) {
        List<String> out = new ArrayList<>();
        for (Field f : c.getDeclaredFields()) if (!Modifier.isStatic(f.getModifiers())) out.add(f.getName());
        out.sort(String::compareTo);
        return out;
    }

    @Test
    public void theResponseCaptureStateLayoutIsUnchanged() {
        assertEquals(Arrays.asList("bundleHash", "cfg", "changeSinceS", "changeValue", "commandPath", "droppedDuplicate", "droppedLate",
                "emitted", "guards", "healthIneligible", "lastEventT0", "lastMode", "lastTs", "lastVpUsable", "loopId", "machine",
                "retainedS", "ring", "tuning", "vpMappedAtCapture"), fields(ResponseCapture.class));
        assertEquals(Arrays.asList("events", "maxCaptureS", "minCaptureS", "open", "preSupportS", "reason", "state"),
                fields(CaptureStateMachine.class));
        assertEquals(Arrays.asList("captureState", "censorReason", "eventId", "inputSequence", "loopId", "pathId", "postAmplitude",
                "preAmplitude", "preNoiseSigmaEu", "t0Ms", "tEndMs", "type"), fields(ResponseEvent.class));
    }
}
