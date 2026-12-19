package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmLoopStructure;
import com.ams.flink.cplm.CplmLoopStructureParser;
import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.contract.RoleObservation;

import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.function.IntFunction;

/** CHG-360..363 test fixtures: 5 s samples with member signals, and Phase 5 structures parsed from envelope JSON. */
final class Phase5Samples {
    static final long START = 1_797_000_000_000L;
    static final long STEP = 5_000L;

    private Phase5Samples() {
    }

    /** A plain GOOD sample. */
    static CplmNormalizedSample sample(String loop, int i, double pv, double sp, double op, String mode) {
        CplmNormalizedSample s = new CplmNormalizedSample();
        s.loopId = loop;
        s.eventTsMs = START + i * STEP;
        s.pv = pv;
        s.sp = sp;
        s.op = op;
        s.mode = mode;
        s.quality = "GOOD";
        s.loopType = "FIC";
        s.roles = new LinkedHashMap<>();
        return s;
    }

    /** Adds a GOOD, fresh member signal. */
    static CplmNormalizedSample with(CplmNormalizedSample s, String role, double value) {
        RoleObservation o = new RoleObservation();
        o.role = role;
        o.value = value;
        o.quality = "GOOD";
        o.sampleTsMs = s.eventTsMs;
        s.roles.put(role, o);
        return s;
    }

    static List<CplmNormalizedSample> series(int n, IntFunction<CplmNormalizedSample> f) {
        List<CplmNormalizedSample> out = new ArrayList<>(n);
        for (int i = 0; i < n; i++) out.add(f.apply(i));
        return out;
    }

    static long end(int n) {
        return START + n * STEP;
    }

    static CplmLoopStructure structure(String loop, String kind, String role, String partners, String settings) {
        String json = "{\"version\":1,\"memberships\":[{\"structureId\":\"p5\",\"kind\":\"" + kind + "\",\"role\":\"" + role
                + "\",\"validFrom\":\"2026-12-01T00:00:00Z\",\"partners\":[" + (partners == null ? "" : partners) + "]"
                + (settings == null ? "" : ",\"settings\":" + settings) + "}]}";
        return CplmLoopStructureParser.parse(loop, json, null);
    }

    static String partner(String loop, String role) {
        return "{\"loopId\":\"" + loop + "\",\"role\":\"" + role + "\"}";
    }
}
