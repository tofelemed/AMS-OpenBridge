package com.ams.flink.cplm.health;

import org.apache.flink.api.common.ExecutionConfig;
import org.apache.flink.api.common.typeinfo.TypeInformation;
import org.apache.flink.api.common.typeutils.TypeSerializer;
import org.apache.flink.api.common.typeutils.TypeSerializerSchemaCompatibility;
import org.apache.flink.api.common.typeutils.TypeSerializerSnapshot;
import org.apache.flink.api.common.typeutils.TypeSerializerSnapshotSerializationUtil;
import org.apache.flink.api.java.typeutils.PojoTypeInfo;
import org.apache.flink.api.java.typeutils.runtime.PojoSerializer;
import org.apache.flink.api.java.typeutils.runtime.kryo.KryoSerializer;
import org.apache.flink.core.memory.DataInputDeserializer;
import org.apache.flink.core.memory.DataOutputSerializer;
import org.junit.Test;

import java.lang.reflect.Field;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.List;

import static com.ams.flink.cplm.health.H2Fixtures.HOUR;
import static com.ams.flink.cplm.health.H2Fixtures.MIN;
import static com.ams.flink.cplm.health.H2Fixtures.T0;
import static com.ams.flink.cplm.health.H2Fixtures.prm;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

/**
 * Loop types H2: savepoint compatibility of the changed state classes.
 * <ul>
 * <li>{@link LoopHealthContextRecord} (Fusion job, MapState "health-by-role", POJO): six fields added. A value written by
 * the pre-H2 serializer (the 16 fields of abfbe1ce) restores under the H2 class after migration, the new fields at their
 * defaults - so it reads as a pre-H2 record (healthMode null) and keeps the old behaviour.</li>
 * <li>{@link DeviceStateMachine} (Instrument Context job, Kryo, ValueState): its state name moved to
 * {@code cplm-device-machine-v2}, so an old Kryo blob is never read under the new class; the new state round-trips.</li>
 * </ul>
 */
public class H2StateCompatibilityTest {
    /** The fields of LoopHealthContextRecord at abfbe1ce (before H2). */
    private static final List<String> PRE_H2 = Arrays.asList("loopId", "role", "deviceId", "bindingId", "eligibility",
            "descriptiveEligibility", "reason", "hasInterval", "fromMs", "toMs", "activeFlags", "collectionState",
            "measurementImpact", "healthStateId", "revision", "emittedAtMs");

    @Test
    @SuppressWarnings({"unchecked", "deprecation"})
    public void loopHealthContextRecord_aPreH2ValueRestoresUnderTheH2Class() throws Exception {
        ExecutionConfig cfg = new ExecutionConfig();
        TypeInformation<LoopHealthContextRecord> ti = TypeInformation.of(LoopHealthContextRecord.class);
        assertTrue("still a POJO (schema evolution applies)", ti instanceof PojoTypeInfo);
        PojoTypeInfo<LoopHealthContextRecord> pojo = (PojoTypeInfo<LoopHealthContextRecord>) ti;

        // the pre-H2 serializer: the same class, only the old fields
        List<Field> fields = new ArrayList<>();
        List<TypeSerializer<?>> serializers = new ArrayList<>();
        for (int i = 0; i < pojo.getArity(); i++) {
            Field f = pojo.getPojoFieldAt(i).getField();
            if (!PRE_H2.contains(f.getName())) continue;
            fields.add(f);
            serializers.add(pojo.getPojoFieldAt(i).getTypeInformation().createSerializer(cfg));
        }
        assertEquals("every pre-H2 field is still there", PRE_H2.size(), fields.size());
        PojoSerializer<LoopHealthContextRecord> old = new PojoSerializer<>(LoopHealthContextRecord.class,
                serializers.toArray(new TypeSerializer[0]), fields.toArray(new Field[0]), cfg);

        LoopHealthContextRecord v = new LoopHealthContextRecord();
        v.loopId = "FIC10401"; v.role = "PV"; v.deviceId = "TT-1"; v.eligibility = "LIMITED"; v.descriptiveEligibility = "LIMITED";
        v.reason = "DRIFT"; v.hasInterval = true; v.fromMs = T0; v.activeFlags = new ArrayList<>(Collections.singletonList("S"));
        v.collectionState = "VERIFIED"; v.revision = 1; v.emittedAtMs = T0;
        DataOutputSerializer out = new DataOutputSerializer(256);
        old.serialize(v, out);
        DataOutputSerializer snap = new DataOutputSerializer(256);
        TypeSerializerSnapshotSerializationUtil.writeSerializerSnapshot(snap, old.snapshotConfiguration());

        TypeSerializerSnapshot<LoopHealthContextRecord> restored = TypeSerializerSnapshotSerializationUtil.readSerializerSnapshot(
                new DataInputDeserializer(snap.getCopyOfBuffer()), getClass().getClassLoader());
        TypeSerializer<LoopHealthContextRecord> now = ti.createSerializer(cfg);
        TypeSerializerSchemaCompatibility<LoopHealthContextRecord> c = restored.resolveSchemaCompatibility(now);
        assertTrue("added fields: compatible after migration, not incompatible", c.isCompatibleAfterMigration() || c.isCompatibleAsIs());

        LoopHealthContextRecord back = restored.restoreSerializer().deserialize(new DataInputDeserializer(out.getCopyOfBuffer()));
        assertEquals("FIC10401", back.loopId);
        assertEquals("LIMITED", back.eligibility);
        assertEquals(Collections.singletonList("S"), back.activeFlags);
        assertNull("reads as a pre-H2 record", back.healthMode);
        assertFalse(back.isH2());
        assertEquals("", back.signalRole);
        assertFalse(back.noComm);

        // and an H2 value round-trips under the new serializer
        v.healthMode = HealthModes.ENFORCE; v.signalRole = "PV"; v.linkKind = "PRIMARY"; v.noComm = true; v.partnerLoopId = "TIC10403";
        v.modeHistoryJson = "[{\"mode\":\"ENFORCE\",\"from_ms\":1}]";
        DataOutputSerializer o2 = new DataOutputSerializer(256);
        now.serialize(v, o2);
        LoopHealthContextRecord b2 = now.deserialize(new DataInputDeserializer(o2.getCopyOfBuffer()));
        assertTrue(b2.isH2());
        assertEquals("TIC10403", b2.partnerLoopId);
        assertTrue(b2.noComm);
        assertEquals(v.modeHistoryJson, b2.modeHistoryJson);
    }

    @Test
    public void deviceStateMachine_theNewStateRoundTripsUnderKryo_underItsNewName() throws Exception {
        assertEquals("cplm-device-machine-v2", CplmInstrumentContextJob.ContextFn.MACHINE_STATE);
        DeviceStateMachine m = new DeviceStateMachine(2 * MIN);
        m.apply(prm("TT-1", T0, 1, "S"), T0);
        m.apply(prm("TT-1", T0 + HOUR, 2, null), T0 + HOUR);
        KryoSerializer<DeviceStateMachine> k = new KryoSerializer<>(DeviceStateMachine.class, new ExecutionConfig());
        DataOutputSerializer out = new DataOutputSerializer(512);
        k.serialize(m, out);
        DeviceStateMachine back = k.deserialize(new DataInputDeserializer(out.getCopyOfBuffer()));
        assertTrue(back.current().noComm);
        assertEquals(Long.valueOf(T0 + HOUR), back.current().noCommSinceMs);
        assertEquals(1, back.current().diagnostics.size());
        // the restored machine keeps the PRM rules: an older row is still ignored, no STALE
        assertTrue(back.apply(prm("TT-1", T0 - HOUR, 3, "F"), T0 + 2 * HOUR).isEmpty());
        assertTrue(back.onTimer(T0 + 4 * 24 * HOUR).isEmpty());
    }

    @Test
    public void loopBindings_stateJsonOfAVersion1BindingStillParses_withTheDefaults() {
        String v1 = "{\"calcInstanceId\":\"FIC10401\",\"parameters\":[{\"name\":\"cplm.loop.binding\",\"value\":"
                + "\"{\\\"bindings\\\":[{\\\"binding_id\\\":\\\"b\\\",\\\"signal_role\\\":\\\"pv\\\",\\\"device_id\\\":\\\"TT-1\\\","
                + "\\\"valid_from_ms\\\":1}]}\"}]}";
        LoopBindings lb = LoopBindings.fromMetadataEnvelope(v1);
        assertEquals(1, lb.bindings.size());
        assertEquals("PRIMARY", lb.bindings.get(0).kind);
        assertEquals("PV", lb.bindings.get(0).laneKey());
        assertEquals(HealthModes.WATCH, lb.healthMode);
        assertTrue(lb.modeHistory.isEmpty());
    }
}
