package com.ams.flink.cplm;

import com.ams.flink.cplm.config.ConfigRejections;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;

import java.time.OffsetDateTime;
import java.util.ArrayList;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Locale;
import java.util.Set;
import java.util.concurrent.ConcurrentHashMap;

/**
 * CHG-261 (loop types Phase 1, design section 3): reads a loop's {@link CplmLoopStructure} from the registry attributes
 * of the metadata envelope - {@code <loop>:cplm.loop.structure} and the {@code links} of {@code <loop>:cplm.loop.evidence}.
 *
 * Never fatal to the stream: a value that does not parse, an unknown version, kind, role, mode or direction is left out
 * (the rest of the value still applies), counted once (cplm_config_rejected, reason LOOP_STRUCTURE_REJECTED) and logged
 * once per loop and problem. An absent key, a blank value, JSON null, {@code {}} or a value with no mode, membership or
 * link all mean "no structure" - the cplm-api sends such an explicit empty value for every loop without one, so a loop
 * that leaves its structure is cleared on the next envelope. {@code peers} is not read here: the peer fan-out keeps
 * reading it exactly as before.
 */
public final class CplmLoopStructureParser {
    private static final ObjectMapper MAPPER = new ObjectMapper();

    static final Set<String> KINDS = Set.of("CASCADE", "RATIO", "SPLIT_RANGE", "OVERRIDE", "FEEDFORWARD");
    static final Set<String> ROLES = Set.of("MASTER", "SLAVE", "RATIO_SLAVE", "WILD_FLOW", "VALVE_A", "VALVE_B", "CANDIDATE", "FF_INPUT");
    static final Set<String> OUTPUT_DRIVES = Set.of("VALVE", "VFD", "SLAVE_SP");
    static final Set<String> NORMAL_MODES = Set.of("AUT", "CAS", "RCAS", "MAN");
    static final Set<String> DIRECTIONS = Set.of("OUT", "IN");

    /** Log-once memory (per TaskManager JVM), bounded so a flood of distinct bad values cannot grow it without end. */
    private static final int MAX_LOGGED = 10_000;
    private static final Set<String> LOGGED = ConcurrentHashMap.newKeySet();

    private CplmLoopStructureParser() {
    }

    /** The loop's structure from a lookup (the operator's broadcast state or a bounded job's map); null when it has none. */
    public static CplmLoopStructure of(String loopId, CplmDynamicsParameterSetSupport.Lookup lookup) {
        if (loopId == null || loopId.isEmpty() || lookup == null) return null;
        try {
            String structure = lookup.get(loopId + ":" + CplmLoopStructure.ATTR);
            if (structure == null) structure = lookup.get(CplmLoopStructure.ATTR + ":" + loopId);
            String evidence = lookup.get(loopId + ":" + CplmParameterSetBroadcastSupport.ATTR_LOOP_EVIDENCE);
            CplmLoopStructure s = parse(loopId, structure, evidence);
            if (s != null) CascadeScales.fill(loopId, s, lookup);      // CHG-268: the cascade's scales, from both members
            return s;
        } catch (RuntimeException e) {
            reject(loopId, "LOOKUP_FAILED", String.valueOf(e.getMessage()));
            return null;
        }
    }

    /** Both attribute values of one loop as one structure; null when neither carries anything. Never throws. */
    public static CplmLoopStructure parse(String loopId, String structureJson, String evidenceJson) {
        CplmLoopStructure s = new CplmLoopStructure();
        s.version = CplmLoopStructure.VERSION;
        try {
            readStructure(loopId, structureJson, s);
        } catch (RuntimeException e) {
            s.normalMode = null;
            s.requiredDuty = null;
            s.dutyExceptModes = null;
            s.measurementKind = null;
            s.operationClass = null;
            s.memberships = new CplmLoopStructure.Membership[0];
            reject(loopId, "STRUCTURE_UNREADABLE", String.valueOf(e.getMessage()));
        }
        try {
            s.links = readLinks(loopId, evidenceJson);
        } catch (RuntimeException e) {
            s.links = new CplmLoopStructure.Link[0];
            reject(loopId, "LINKS_UNREADABLE", String.valueOf(e.getMessage()));
        }
        return s.isEmpty() ? null : s;
    }

    static void readStructure(String loopId, String json, CplmLoopStructure into) {
        JsonNode n = tree(loopId, json, "STRUCTURE_NOT_JSON");
        if (n == null || n.isNull() || n.isMissingNode()) return;            // absent or the explicit empty value
        if (!n.isObject()) {
            reject(loopId, "STRUCTURE_NOT_AN_OBJECT", json);
            return;
        }
        if (n.size() == 0) return;                                           // {} = empty
        JsonNode v = n.get("version");
        int version = v == null || v.isNull() ? CplmLoopStructure.VERSION : v.asInt(-1);
        if (version != CplmLoopStructure.VERSION) {
            reject(loopId, "STRUCTURE_VERSION_UNKNOWN", String.valueOf(v));
            return;
        }
        String mode = upper(n.get("normalMode"));
        if (mode != null) {
            if (NORMAL_MODES.contains(mode)) into.normalMode = mode;
            else reject(loopId, "NORMAL_MODE_UNKNOWN", mode);
        }
        readDuty(loopId, n.get("requiredDuty"), into);                       // CHG-420 (R02 D10)
        readLoopClass(loopId, n, into);                                      // CHG-415 (R02 13 / 18)
        JsonNode ms = n.get("memberships");
        if (ms == null || ms.isNull()) return;
        if (!ms.isArray()) {
            reject(loopId, "MEMBERSHIPS_NOT_AN_ARRAY", ms.toString());
            return;
        }
        List<CplmLoopStructure.Membership> out = new ArrayList<>();
        for (JsonNode m : ms) {
            CplmLoopStructure.Membership x = membership(loopId, m);
            if (x != null) out.add(x);
        }
        into.memberships = out.toArray(new CplmLoopStructure.Membership[0]);
    }

    static CplmLoopStructure.Membership membership(String loopId, JsonNode m) {
        if (m == null || !m.isObject()) {
            reject(loopId, "MEMBERSHIP_NOT_AN_OBJECT", String.valueOf(m));
            return null;
        }
        String kind = upper(m.get("kind"));
        String role = upper(m.get("role"));
        if (kind == null || !KINDS.contains(kind) || role == null || !ROLES.contains(role)) {
            reject(loopId, "MEMBERSHIP_KIND_OR_ROLE_UNKNOWN", kind + "/" + role);
            return null;
        }
        CplmLoopStructure.Membership x = new CplmLoopStructure.Membership();
        x.structureId = text(m.get("structureId"));
        x.kind = kind;
        x.role = role;
        String drives = upper(m.get("outputDrives"));
        if (drives != null) {
            if (OUTPUT_DRIVES.contains(drives)) x.outputDrives = drives;
            else reject(loopId, "OUTPUT_DRIVES_UNKNOWN", drives);
        }
        x.validFromMs = epochMs(loopId, m.get("validFrom"));
        JsonNode ps = m.get("partners");
        List<CplmLoopStructure.Partner> partners = new ArrayList<>();
        if (ps != null && ps.isArray()) {
            for (JsonNode p : ps) {
                String partner = p != null && p.isObject() ? text(p.get("loopId")) : null;
                String partnerRole = p != null && p.isObject() ? upper(p.get("role")) : null;
                if (partner == null || partnerRole == null || !ROLES.contains(partnerRole)) {
                    reject(loopId, "PARTNER_UNREADABLE", String.valueOf(p));
                    continue;
                }
                CplmLoopStructure.Partner y = new CplmLoopStructure.Partner();
                y.loopId = partner;
                y.role = partnerRole;
                partners.add(y);
            }
        } else if (ps != null && !ps.isNull()) {
            reject(loopId, "PARTNERS_NOT_AN_ARRAY", ps.toString());
        }
        x.partners = partners.toArray(new CplmLoopStructure.Partner[0]);
        speedRatio(x, m.get("speedRatio"));
        cascadeSettings(x, m.get("settings"));                     // R02 L2 (CHG-398)
        settings(x, m.get("settings"));
        return x;
    }

    /** CHG-359 (loop types Phase 5): the known settings of a Phase 5 membership; unreadable values stay null. Never throws. */
    static void settings(CplmLoopStructure.Membership x, JsonNode n) {
        if (n == null || !n.isObject() || "CASCADE".equals(x.kind)) return;
        x.ratio = positive(n.get("ratio"));
        x.ratioLowWildFlow = number(n.get("ratioLowWildFlow"), 0, Double.MAX_VALUE);
        x.aClosedAt = number(n.get("aClosedAt"), 0, 100);
        x.aOpenAt = number(n.get("aOpenAt"), 0, 100);
        x.bClosedAt = number(n.get("bClosedAt"), 0, 100);
        x.bOpenAt = number(n.get("bOpenAt"), 0, 100);
        x.splitDeadBand = number(n.get("splitDeadBand"), 0, 10);
        String sel = upper(n.get("selector"));
        x.selector = "LOW".equals(sel) || "HIGH".equals(sel) ? sel : null;
        // R02 (CHG-400..409): optional settings the plant supplies later; an unreadable value stays null (= not declared)
        x.ratioBias = number(n.get("ratioBias"), -Double.MAX_VALUE, Double.MAX_VALUE);
        x.ratioConversion = positive(n.get("ratioConversion"));
        Double wd = positive(n.get("wildDensity")), cd = positive(n.get("controlledDensity"));
        if (wd != null && cd != null) { x.wildDensity = wd; x.controlledDensity = cd; }
        Double lo = number(n.get("ratioSpLow"), -Double.MAX_VALUE, Double.MAX_VALUE);
        Double hi = number(n.get("ratioSpHigh"), -Double.MAX_VALUE, Double.MAX_VALUE);
        if (lo == null || hi == null || lo < hi) { x.ratioSpLow = lo; x.ratioSpHigh = hi; }
        x.ratioBasis = oneOf(upper(n.get("ratioBasis")), "MASS", "VOLUME", "MOLAR");
        x.reverseFlow = oneOf(upper(n.get("reverseFlow")), "EXCLUDE", "ALLOW");
        x.aAvailable = bool(n.get("aAvailable"));
        x.bAvailable = bool(n.get("bAvailable"));
        x.vpBranch = upper(n.get("vpBranch"));
        x.branches = branches(n.get("branches"));
    }

    /** R02 (CHG-404): the list of valves (2..8, each closed != open, names unique); null when absent or any entry is unusable. */
    static CplmLoopStructure.Branch[] branches(JsonNode a) {
        if (a == null || !a.isArray() || a.size() < 2 || a.size() > 8) return null;
        List<CplmLoopStructure.Branch> out = new ArrayList<>();
        Set<String> names = new LinkedHashSet<>();
        for (JsonNode b : a) {
            if (b == null || !b.isObject()) return null;
            CplmLoopStructure.Branch x = new CplmLoopStructure.Branch();
            x.name = upper(b.get("name"));
            x.closedAt = number(b.get("closedAt"), 0, 100);
            x.openAt = number(b.get("openAt"), 0, 100);
            x.available = bool(b.get("available"));
            if (x.name == null || !names.add(x.name) || x.closedAt == null || x.openAt == null
                    || Math.abs(x.openAt - x.closedAt) < 1e-9) return null;
            out.add(x);
        }
        return out.toArray(new CplmLoopStructure.Branch[0]);
    }

    private static Boolean bool(JsonNode v) {
        return v != null && v.isBoolean() ? v.asBoolean() : null;
    }

    private static String oneOf(String v, String... allowed) {
        if (v == null) return null;
        for (String a : allowed) if (a.equals(v)) return v;
        return null;
    }

    private static Double number(JsonNode v, double lo, double hi) {
        if (v == null || !v.isNumber()) return null;
        double d = v.asDouble();
        return Double.isFinite(d) && d >= lo && d <= hi ? d : null;
    }

    private static Double positive(JsonNode v) {
        Double d = number(v, 0, Double.MAX_VALUE);
        return d != null && d > 0 ? d : null;
    }

    /**
     * CHG-294 (loop types Phase 3): the membership's model-based speed ratio ({@code speedRatio}: value, state, reason, atMs),
     * absent until cplm-api has a pair record for the structure. An unreadable value leaves the fields null (the Long job then
     * keeps the integral-time proxy); never throws.
     */
    static void speedRatio(CplmLoopStructure.Membership x, JsonNode r) {
        if (r == null || !r.isObject()) return;
        String state = upper(r.get("state"));
        if (state == null || !java.util.Arrays.asList("GOOD", "ACCEPTABLE", "POOR", "NOT_RESOLVABLE").contains(state)) return;
        x.speedRatioState = state;
        JsonNode v = r.get("value");
        x.speedRatio = v != null && v.isNumber() && Double.isFinite(v.asDouble()) && v.asDouble() > 0 ? v.asDouble() : null;
        x.speedRatioReason = text(r.get("reason"));
        JsonNode at = r.get("atMs");
        x.speedRatioAtMs = at != null && at.isNumber() ? at.asLong() : null;
        x.speedRatioInnerModelState = modelState(r.get("innerModelState"));   // R02 M1 (CHG-394)
        x.speedRatioOuterModelState = modelState(r.get("outerModelState"));
    }

    /** VALIDATED / CANDIDATE, anything else null. */
    private static String modelState(JsonNode v) {
        String s = upper(v);
        return "VALIDATED".equals(s) || "CANDIDATE".equals(s) ? s : null;
    }

    /**
     * R02 L2 (CHG-398): a CASCADE membership's declared link transforms - {@code linkBias} (any finite number, slave SP
     * engineering unit) and {@code linkRateLimit} (> 0, EU/s) - and (CHG-415) {@code cascadeLevels} (whole number 2..6). Absent
     * or unreadable = not declared. Never throws.
     */
    static void cascadeSettings(CplmLoopStructure.Membership x, JsonNode n) {
        if (n == null || !n.isObject() || !"CASCADE".equals(x.kind)) return;
        JsonNode b = n.get("linkBias");
        x.linkBias = b != null && b.isNumber() && Double.isFinite(b.asDouble()) ? b.asDouble() : null;
        x.linkRateLimit = positive(n.get("linkRateLimit"));
        Double levels = number(n.get("cascadeLevels"), 2, 6);                // CHG-415: whole numbers only
        x.cascadeLevels = levels != null && levels == Math.floor(levels) ? levels.intValue() : null;
    }

    static final Set<String> MEASUREMENT_KINDS = Set.of("DIRECT", "VOTED_2OO3", "MEDIAN_SELECTED", "COMPENSATED");
    static final Set<String> OPERATION_CLASSES = Set.of("CONTINUOUS", "BATCH_RECIPE");

    /**
     * CHG-415 (R02 13 / 18): {@code measurementKind} and {@code operationClass}; the defaults DIRECT / CONTINUOUS and an absent
     * key = null (nothing declared); an unknown word is rejected (counted, logged) and left null.
     */
    static void readLoopClass(String loopId, JsonNode n, CplmLoopStructure into) {
        String kind = upper(n.get("measurementKind"));
        if (kind != null && !MEASUREMENT_KINDS.contains(kind)) reject(loopId, "MEASUREMENT_KIND_UNKNOWN", kind);
        else if (kind != null && !"DIRECT".equals(kind)) into.measurementKind = kind;
        String op = upper(n.get("operationClass"));
        if (op != null && !OPERATION_CLASSES.contains(op)) reject(loopId, "OPERATION_CLASS_UNKNOWN", op);
        else if (op != null && !"CONTINUOUS".equals(op)) into.operationClass = op;
    }

    /** The typed links of {@code cplm.loop.evidence}; empty when the value or its {@code links} is absent (an older cplm-api). */
    static CplmLoopStructure.Link[] readLinks(String loopId, String evidenceJson) {
        JsonNode n = tree(loopId, evidenceJson, "EVIDENCE_NOT_JSON");
        if (n == null || !n.isObject()) return new CplmLoopStructure.Link[0];
        JsonNode ls = n.get("links");
        if (ls == null || ls.isNull()) return new CplmLoopStructure.Link[0];
        if (!ls.isArray()) {
            reject(loopId, "LINKS_NOT_AN_ARRAY", ls.toString());
            return new CplmLoopStructure.Link[0];
        }
        List<CplmLoopStructure.Link> out = new ArrayList<>();
        Set<String> seen = new LinkedHashSet<>();
        for (JsonNode l : ls) {
            String other = l != null && l.isObject() ? text(l.get("loopId")) : null;
            String rel = l != null && l.isObject() ? upper(l.get("relType")) : null;
            String dir = l != null && l.isObject() ? upper(l.get("direction")) : null;
            if (other == null || rel == null || dir == null || !DIRECTIONS.contains(dir) || other.equalsIgnoreCase(loopId)) {
                reject(loopId, "LINK_UNREADABLE", String.valueOf(l));
                continue;
            }
            if (!seen.add(other + "|" + rel + "|" + dir)) continue;
            CplmLoopStructure.Link x = new CplmLoopStructure.Link();
            x.loopId = other;
            x.relType = rel;
            x.direction = dir;
            out.add(x);
        }
        return out.toArray(new CplmLoopStructure.Link[0]);
    }

    /** The JSON tree of an attribute value (a JSON string holding JSON is unwrapped once); null when blank or unreadable. */
    private static JsonNode tree(String loopId, String json, String reason) {
        if (json == null || json.isBlank()) return null;
        try {
            JsonNode n = MAPPER.readTree(json);
            if (n != null && n.isTextual()) n = n.asText().isBlank() ? null : MAPPER.readTree(n.asText());
            return n;
        } catch (Exception e) {
            reject(loopId, reason, json);
            return null;
        }
    }

    private static long epochMs(String loopId, JsonNode v) {
        if (v == null || v.isNull()) return 0;
        if (v.isNumber()) return v.asLong();
        String t = v.asText("").trim();
        if (t.isEmpty()) return 0;
        try {
            return OffsetDateTime.parse(t).toInstant().toEpochMilli();
        } catch (Exception e) {
            reject(loopId, "VALID_FROM_UNREADABLE", t);
            return 0;
        }
    }

    private static String text(JsonNode n) {
        if (n == null || n.isNull() || n.isMissingNode() || n.isContainerNode()) return null;
        String t = n.asText("").replace("﻿", "").trim();
        return t.isEmpty() ? null : t;
    }

    /** CHG-420: {"kind":"ALWAYS"} or {"kind":"EXCEPT_MODES","exceptModes":["AUT",..]}; anything else = not declared. */
    static void readDuty(String loopId, JsonNode d, CplmLoopStructure into) {
        if (d == null || d.isNull() || d.isMissingNode()) return;
        String kind = d.isObject() ? upper(d.get("kind")) : null;
        if (!"ALWAYS".equals(kind) && !"EXCEPT_MODES".equals(kind)) {
            reject(loopId, "REQUIRED_DUTY_UNKNOWN", d.toString());
            return;
        }
        java.util.List<String> modes = new java.util.ArrayList<>();
        JsonNode ms = d.get("exceptModes");
        if (ms != null && ms.isArray()) for (JsonNode m : ms) {
            String w = upper(m);
            if (w != null && com.ams.flink.cplm.structure.CompoundMode.actual(w) != null) modes.add(w);
        }
        if ("EXCEPT_MODES".equals(kind) && modes.isEmpty()) {
            reject(loopId, "REQUIRED_DUTY_NO_EXCEPTIONS", d.toString());
            return;
        }
        into.requiredDuty = kind;
        into.dutyExceptModes = "EXCEPT_MODES".equals(kind) ? modes.toArray(new String[0]) : null;
    }

    private static String upper(JsonNode n) {
        String t = text(n);
        return t == null ? null : t.toUpperCase(Locale.ROOT);
    }

    /** Counted and logged once per loop, problem and value; never thrown. */
    static void reject(String loopId, String reason, String detail) {
        String d = detail == null ? "" : detail;
        String key = loopId + "|" + reason + "|" + d.hashCode();
        if (LOGGED.size() >= MAX_LOGGED || !LOGGED.add(key)) return;
        ConfigRejections.count("LOOP_STRUCTURE_REJECTED");
        System.out.println("CPLM_LOOP_STRUCTURE_REJECTED loop=" + loopId + " reason=" + reason
                + " value=" + (d.length() > 200 ? d.substring(0, 200) + "..." : d));
    }
}
