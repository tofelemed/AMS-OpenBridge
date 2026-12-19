package com.ams.flink.cplm.structure;

import com.ams.flink.cplm.CplmLoopStructure;
import com.ams.flink.cplm.CplmNormalizedSample;
import com.ams.flink.cplm.structure.CompoundMode.Word;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;

import java.io.Serializable;
import java.util.Iterator;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;

/**
 * CHG-420 (SME review R02 15.2 / E15 / D10 / T34, item M5): the time a loop with a declared normal mode spent in each mode,
 * and - only when the registry also declares the loop's required duty - its normal-mode compliance over the time the mode was
 * required AND known: {@code closed_when_required / required_known}. Unknown time is never folded into "off normal" and is
 * shown on its own (unknown / total, unknown-required / total-required). A share with no time under it is null (unavailable),
 * never 0 or 100 %.
 *
 * <p>Required duty (registry {@code cplm.loop.structure.requiredDuty}, plant item D10): {@code ALWAYS} - the normal mode is
 * required all the time; {@code EXCEPT_MODES} - required except while the loop is in one of the listed approved modes (e.g.
 * AUT for an approved direct start-up of a slave). Time with an unknown mode is required time of unknown state (it cannot be
 * shown to be an approved exception). No declaration (D10 pending): the known mode time and residence are published, no
 * compliance share ({@link #requiredPct} null) and therefore no verdict anywhere.
 *
 * <p>Weights: one per sample (the historian's regular grid; the numbers equal a sample count) or the sample's hold duration for
 * irregular updates ({@code com.ams.flink.cplm.engine.TimeWeights}, item M12). Shares are fractions 0..1 of the weights.
 */
public class NormalModeDetail implements Serializable {
    private static final long serialVersionUID = 1L;

    public static final String DUTY_ALWAYS = "ALWAYS";
    public static final String DUTY_EXCEPT_MODES = "EXCEPT_MODES";
    public static final String UNKNOWN = "UNKNOWN";

    /** SAMPLES (equal weights) or TIME (hold durations). */
    public String basis = "SAMPLES";
    /** In the normal mode, of the time the mode was known; null when no mode was known. */
    public Double knownPct;
    /** Unknown mode, of all the time; null when there was no time. */
    public Double unknownPct;
    /** Each actual mode word (and UNKNOWN), of all the time; insertion order = first seen. */
    public LinkedHashMap<String, Double> residence = new LinkedHashMap<>();
    /** ALWAYS / EXCEPT_MODES; null = not declared (no compliance verdict). */
    public String requiredDuty;
    /** Closed (in the normal mode) when required, of the required-and-known time; null without a duty or such time. */
    public Double requiredPct;
    /** Required time of unknown mode, of all the required time; null without a duty or required time. */
    public Double requiredUnknownPct;

    public NormalModeDetail() {
    }

    /** Whether the loop's normal mode is required while it is in {@code w} (null = mode unknown: required, state unknown). */
    static boolean required(String duty, String[] exceptModes, Word w) {
        if (!DUTY_EXCEPT_MODES.equals(duty) || w == null || exceptModes == null) return true;
        for (String e : exceptModes) if (e != null && w.name().equals(e.trim().toUpperCase(Locale.ROOT))) return false;
        return true;
    }

    /**
     * The detail of {@code samples} for {@code normalMode} and the newest sample's duty declaration; {@code weights} null =
     * one per sample, else one weight per sample (same order). Null when {@code normalMode} is null.
     */
    public static NormalModeDetail of(List<CplmNormalizedSample> samples, String normalMode, double[] weights) {
        if (normalMode == null) return null;
        CplmLoopStructure st = newestStructure(samples);
        String duty = st == null ? null : st.requiredDuty;
        String[] except = st == null ? null : st.dutyExceptModes;
        NormalModeDetail d = new NormalModeDetail();
        d.basis = weights == null ? "SAMPLES" : "TIME";
        d.requiredDuty = DUTY_ALWAYS.equals(duty) || DUTY_EXCEPT_MODES.equals(duty) ? duty : null;
        double total = 0, unknown = 0, known = 0, inNormal = 0, req = 0, reqUnknown = 0, reqKnown = 0, reqClosed = 0;
        LinkedHashMap<String, Double> time = new LinkedHashMap<>();
        int n = samples == null ? 0 : samples.size();
        for (int i = 0; i < n; i++) {
            CplmNormalizedSample s = samples.get(i);
            double w = weights == null ? 1.0 : weights[i];
            if (s == null || !(w > 0)) continue;
            Word word = CompoundMode.actual(s.mode);
            total += w;
            time.merge(word == null ? UNKNOWN : word.name(), w, Double::sum);
            boolean in = word != null && NormalMode.in(normalMode, s.mode);
            if (word == null) unknown += w;
            else {
                known += w;
                if (in) inNormal += w;
            }
            if (d.requiredDuty != null && required(d.requiredDuty, except, word)) {
                req += w;
                if (word == null) reqUnknown += w;
                else {
                    reqKnown += w;
                    if (in) reqClosed += w;
                }
            }
        }
        d.knownPct = known > 0 ? inNormal / known : null;
        d.unknownPct = total > 0 ? unknown / total : null;
        if (total > 0) for (Map.Entry<String, Double> e : time.entrySet()) d.residence.put(e.getKey(), e.getValue() / total);
        if (d.requiredDuty != null) {
            d.requiredPct = reqKnown > 0 ? reqClosed / reqKnown : null;
            d.requiredUnknownPct = req > 0 ? reqUnknown / req : null;
        }
        return d;
    }

    private static CplmLoopStructure newestStructure(List<CplmNormalizedSample> samples) {
        if (samples == null) return null;
        for (int i = samples.size() - 1; i >= 0; i--) {
            CplmNormalizedSample s = samples.get(i);
            if (s != null) return s.loopStructure;
        }
        return null;
    }

    public void write(ObjectNode o) {
        o.put("basis", basis);
        num(o, "known_pct", knownPct);
        num(o, "unknown_pct", unknownPct);
        ObjectNode r = o.putObject("residence");
        for (Map.Entry<String, Double> e : residence.entrySet()) r.put(e.getKey(), e.getValue());
        if (requiredDuty == null) o.putNull("required_duty"); else o.put("required_duty", requiredDuty);
        num(o, "required_pct", requiredPct);
        num(o, "required_unknown_pct", requiredUnknownPct);
    }

    public static NormalModeDetail read(JsonNode n) {
        if (n == null || !n.isObject()) return null;
        NormalModeDetail d = new NormalModeDetail();
        d.basis = n.path("basis").asText("SAMPLES");
        d.knownPct = dbl(n, "known_pct");
        d.unknownPct = dbl(n, "unknown_pct");
        JsonNode r = n.path("residence");
        if (r.isObject()) {
            for (Iterator<Map.Entry<String, JsonNode>> it = r.fields(); it.hasNext(); ) {
                Map.Entry<String, JsonNode> e = it.next();
                if (e.getValue().isNumber()) d.residence.put(e.getKey(), e.getValue().asDouble());
            }
        }
        d.requiredDuty = n.hasNonNull("required_duty") ? n.get("required_duty").asText() : null;
        d.requiredPct = dbl(n, "required_pct");
        d.requiredUnknownPct = dbl(n, "required_unknown_pct");
        return d;
    }

    private static Double dbl(JsonNode n, String k) {
        return n.path(k).isNumber() ? n.get(k).asDouble() : null;
    }

    private static void num(ObjectNode o, String k, Double v) {
        if (v == null || !Double.isFinite(v)) o.putNull(k); else o.put(k, v.doubleValue());
    }
}
