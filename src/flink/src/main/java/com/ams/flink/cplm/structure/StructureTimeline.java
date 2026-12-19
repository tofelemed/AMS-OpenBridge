package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CascadeScales;
import com.ams.flink.cplm.CplmDynamicsParameterSetSupport;
import com.ams.flink.cplm.CplmLoopStructure;
import com.ams.flink.cplm.CplmLoopStructureParser;
import com.ams.flink.cplm.CplmParameterSetBroadcastSupport;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;

import java.io.Serializable;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.Base64;
import java.util.Collections;
import java.util.HashMap;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;

/**
 * CHG-344 (loop types Phase 4, item 4.3): the control structure each loop had AT A TIME, for the bounded paths
 * (backfill recalculation, historical replay, on-demand evaluation). cplm-api sends, for every loop that is or was a
 * structure member in the run's range and for its partners, the exact {@code cplm.loop.structure} envelope value per
 * period ({@code --structures-b64} / the request's {@code structures}):
 * {@code [{"loop_id","from_ms","to_ms"(null = open),"structure":"<envelope value>"}]} - a structure counts from
 * max(valid_from, confirmed_at) to valid_to, the speed ratio as it was published then.
 *
 * <ul>
 *   <li>A listed loop: the segment covering the instant, parsed exactly as the live profile join parses the envelope
 *       (with the registry's typed links and the members' engineering scales); an instant no segment covers reads as the
 *       loop's links only (no membership, no normal mode).</li>
 *   <li>A loop that is not listed (every standalone loop; an older cplm-api): the registry's current envelope, exactly as
 *       before Phase 4 ({@link CplmLoopStructureParser#of}), except that a membership whose valid-from lies after the
 *       instant is left out (that structure did not exist yet).</li>
 * </ul>
 * One instance per segment (the live join shares one per loop between its samples); never mutate what it returns.
 */
public final class StructureTimeline implements Serializable {
    private static final long serialVersionUID = 1L;
    private static final ObjectMapper MAPPER = new ObjectMapper();
    public static final StructureTimeline EMPTY = new StructureTimeline(Collections.emptyMap());

    /** One period of one loop. */
    static final class Segment implements Serializable {
        private static final long serialVersionUID = 1L;
        final long fromMs;
        final long toMs;            // Long.MAX_VALUE = open
        final String json;

        Segment(long fromMs, long toMs, String json) {
            this.fromMs = fromMs;
            this.toMs = toMs;
            this.json = json;
        }
    }

    private final Map<String, List<Segment>> byLoop;
    private transient Map<String, CplmLoopStructure> memo;

    private StructureTimeline(Map<String, List<Segment>> byLoop) {
        this.byLoop = byLoop;
    }

    /** From the base64 argument; null or blank = {@link #EMPTY}. A value that does not decode fails the run. */
    public static StructureTimeline fromB64(String b64) {
        if (b64 == null || b64.trim().isEmpty()) return EMPTY;
        try {
            return parse(MAPPER.readTree(new String(Base64.getDecoder().decode(b64.trim()), StandardCharsets.UTF_8)));
        } catch (java.io.IOException | IllegalArgumentException e) {
            throw new IllegalArgumentException("--structures-b64 does not decode to a JSON list: " + e.getMessage(), e);
        }
    }

    /** From the JSON list (a request's {@code structures}); null / missing = {@link #EMPTY}. */
    public static StructureTimeline parse(JsonNode list) {
        if (list == null || list.isNull() || list.isMissingNode()) return EMPTY;
        if (!list.isArray()) throw new IllegalArgumentException("structures is not a JSON list");
        Map<String, List<Segment>> out = new HashMap<>();
        for (JsonNode n : list) {
            String loop = n.path("loop_id").asText("").trim();
            if (loop.isEmpty() || !n.has("from_ms")) throw new IllegalArgumentException("a structure segment needs loop_id and from_ms: " + n);
            JsonNode to = n.get("to_ms");
            JsonNode s = n.get("structure");
            String json = s == null || s.isNull() ? null : s.isTextual() ? s.asText() : s.toString();
            out.computeIfAbsent(loop, k -> new ArrayList<>()).add(new Segment(n.get("from_ms").asLong(),
                    to == null || to.isNull() ? Long.MAX_VALUE : to.asLong(), json));
        }
        for (List<Segment> l : out.values()) l.sort((a, b) -> Long.compare(a.fromMs, b.fromMs));
        return new StructureTimeline(out);
    }

    public boolean isEmpty() {
        return byLoop.isEmpty();
    }

    /** Whether cplm-api sent periods for the loop (a loop that is or was a member, or a member's partner). */
    public boolean lists(String loopId) {
        return loopId != null && byLoop.containsKey(loopId);
    }

    public Set<String> listed() {
        return Collections.unmodifiableSet(byLoop.keySet());
    }

    /** The structure of {@code loopId} at {@code tMs}, as the live join had it then; null = none. */
    public CplmLoopStructure at(String loopId, long tMs, CplmDynamicsParameterSetSupport.Lookup lookup) {
        if (loopId == null) return null;
        if (memo == null) memo = new HashMap<>();
        List<Segment> segs = byLoop.get(loopId);
        if (segs != null) {
            int i = indexAt(segs, tMs);
            String key = loopId + "|" + i;
            if (memo.containsKey(key)) return memo.get(key);
            String json = i < 0 ? null : segs.get(i).json;
            String evidence = lookup == null ? null : lookup.get(loopId + ":" + CplmParameterSetBroadcastSupport.ATTR_LOOP_EVIDENCE);
            CplmLoopStructure s = CplmLoopStructureParser.parse(loopId, json, evidence);
            if (s != null) CascadeScales.fill(loopId, s, lookup);
            memo.put(key, s);
            return s;
        }
        String base = "now|" + loopId;
        if (!memo.containsKey(base)) memo.put(base, CplmLoopStructureParser.of(loopId, lookup));
        CplmLoopStructure now = memo.get(base);
        return notBefore(loopId, now, tMs);
    }

    /** The registry's current structure without the memberships that began after {@code tMs} (same instance when none did). */
    private CplmLoopStructure notBefore(String loopId, CplmLoopStructure now, long tMs) {
        if (now == null || now.memberships == null || now.memberships.length == 0) return now;
        StringBuilder mask = new StringBuilder();
        for (CplmLoopStructure.Membership m : now.memberships) mask.append(m != null && m.validFromMs > tMs ? '0' : '1');
        if (mask.indexOf("0") < 0) return now;
        String key = "now|" + loopId + "|" + mask;
        CplmLoopStructure cached = memo.get(key);
        if (cached != null || memo.containsKey(key)) return cached;
        CplmLoopStructure c = new CplmLoopStructure();
        c.version = now.version;
        c.normalMode = now.normalMode;
        c.requiredDuty = now.requiredDuty;                                   // CHG-420
        c.dutyExceptModes = now.dutyExceptModes;
        c.measurementKind = now.measurementKind;                             // CHG-399: the loop class is the loop's, not a membership's
        c.operationClass = now.operationClass;
        c.links = now.links;
        List<CplmLoopStructure.Membership> kept = new ArrayList<>();
        for (int i = 0; i < now.memberships.length; i++) if (mask.charAt(i) == '1') kept.add(now.memberships[i]);
        c.memberships = kept.toArray(new CplmLoopStructure.Membership[0]);
        CplmLoopStructure out = c.isEmpty() ? null : c;
        memo.put(key, out);
        return out;
    }

    private static int indexAt(List<Segment> segs, long t) {
        int found = -1;
        for (int i = 0; i < segs.size(); i++) {
            Segment s = segs.get(i);
            if (s.fromMs > t) break;
            if (t < s.toMs) found = i;
        }
        return found;
    }

    /** The cascade partner the loop names at {@code tMs} (the live fan-out's rule, CHG-271); null = none. */
    public String partnerAt(String loopId, long tMs, CplmDynamicsParameterSetSupport.Lookup lookup) {
        return PairEvaluator.partnerOf(PairEvaluator.cascadeMembership(at(loopId, tMs, lookup)));
    }

    /**
     * Every cascade partner the loop has at some instant of [fromMs, toMs): the segments' partners for a listed loop, the
     * registry's current partner otherwise. Empty for a standalone loop.
     */
    public Set<String> partners(String loopId, long fromMs, long toMs, CplmDynamicsParameterSetSupport.Lookup lookup) {
        Set<String> out = new LinkedHashSet<>();
        List<Segment> segs = loopId == null ? null : byLoop.get(loopId);
        if (segs == null) {
            String p = PairEvaluator.partnerOf(PairEvaluator.cascadeMembership(at(loopId, toMs - 1, lookup)));
            if (p != null && !p.equalsIgnoreCase(loopId)) out.add(p);
            return out;
        }
        for (Segment s : segs) {
            if (s.toMs <= fromMs || s.fromMs >= toMs) continue;
            String p = partnerAt(loopId, Math.max(s.fromMs, fromMs), lookup);
            if (p != null && !p.equalsIgnoreCase(loopId)) out.add(p);
        }
        return out;
    }
}
