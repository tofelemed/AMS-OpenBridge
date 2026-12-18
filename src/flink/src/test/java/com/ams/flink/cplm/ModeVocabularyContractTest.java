package com.ams.flink.cplm;

import com.ams.flink.cplm.response.ResponseJobConfig;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.junit.Test;

import java.io.File;
import java.util.ArrayList;
import java.util.Iterator;
import java.util.LinkedHashMap;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Set;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertTrue;

/**
 * CHG-260: the engine's mode vocabulary matches contracts/mode-vocabulary/v1.json, and no word recognised before v1
 * changes its automatic answer (RCAS is the one designed change). The contract is found by walking up from the working
 * directory (src/flink in a checkout; the Docker build mounts the repo's contracts/ at /contracts, which is ../../contracts
 * from /build), or from -Dmode.vocabulary.contract=<path>.
 */
public class ModeVocabularyContractTest {
    private static final ObjectMapper M = new ObjectMapper();

    /** The v2.10.3 engine (CplmNormalizedSample.isAutoMode before CHG-260), verbatim. */
    private static final Set<String> OLD_AUTO = Set.of("AUTO", "AUT", "A", "AUTOMATIC", "NORMAL", "NORM",
            "CAS", "CASC", "CASCADE", "RSP", "DDC", "SUP", "SUPERVISORY");
    private static final Set<String> OLD_MANUAL = Set.of("MAN", "MANUAL", "M", "IMAN", "ROUT", "LO", "LOCAL", "OFF", "TRACK");

    private static boolean oldIsAuto(String mode) {
        if (mode == null) return false;
        String m = mode.trim().toUpperCase();
        if (m.isEmpty() || "UNKNOWN".equals(m)) return false;
        if (OLD_MANUAL.contains(m)) return false;
        if (OLD_AUTO.contains(m)) return true;
        return m.contains("AUTO") || m.contains("CASCADE");
    }

    /** The v2.10.3 System Response capture rule (ResponseJobConfig.capturesIn before CHG-260), verbatim. */
    private static boolean oldCapturesIn(String mode, Set<String> captureModes) {
        String m = ResponseJobConfig.canonicalMode(mode);
        return m != null && !OLD_MANUAL.contains(m) && captureModes != null && captureModes.contains(m);
    }

    static File contractFile() {
        String explicit = System.getProperty("mode.vocabulary.contract");
        if (explicit != null && new File(explicit).isFile()) return new File(explicit);
        File dir = new File(System.getProperty("user.dir")).getAbsoluteFile();
        for (int i = 0; dir != null && i < 8; i++, dir = dir.getParentFile()) {
            File f = new File(dir, "contracts/mode-vocabulary/v1.json");
            if (f.isFile()) return f;
        }
        throw new AssertionError("contracts/mode-vocabulary/v1.json not found above " + System.getProperty("user.dir")
                + " - run from a checkout, mount the repo's contracts/ next to the build (scripts/build-flink-jar.ps1 does),"
                + " or pass -Dmode.vocabulary.contract=<path>");
    }

    static JsonNode contract() throws Exception {
        return M.readTree(contractFile());
    }

    /** Every input whose answer must not change: each old word, lower-case and padded, the new words, compounds, junk. */
    static List<String> probes(JsonNode contract) {
        Set<String> p = new LinkedHashSet<>();
        Set<String> words = new LinkedHashSet<>(OLD_AUTO);
        words.addAll(OLD_MANUAL);
        for (Iterator<String> it = contract.path("words").fieldNames(); it.hasNext(); ) words.add(it.next());
        for (String w : words) {
            p.add(w);
            p.add(w.toLowerCase(Locale.ROOT));
            p.add(" " + w + " ");
            p.add(w + "\t");
        }
        String[] tricky = {"", " ", "UNKNOWN", "unknown", " Unknown ", "AUT IMAN", "IMAN AUT", "AUTO-CAS", "Auto-Cas",
                "AUTO CAS", "CASCADE-SLAVE", "MAN-AUTO", "IMAN-TRACK", "AUTOMANUAL", "NOT AUTO", "NO-AUTO", "LOCAL AUTO",
                "OFFAUTO", "CASCADED", "XCASCADEX", "R-CAS", "RCAS1", "CAS2", "AUT/MAN", "MAN/AUT", "O/S AUTO", "OOS-CAS",
                "TRACKING", "PRIMARY", "OUT OF SERVICE", "0", "1", "2", "3", "4", "5", "-1", "AU", "AUTOM", "NOR", "SUPV",
                "﻿AUT", "﻿AUTO", " AUT", "AUT ", "ＡＵＴ", "auto\n", "cascade", "Cascade Slave"};
        for (String t : tricky) p.add(t);
        List<String> out = new ArrayList<>(p);
        out.add(null);
        return out;
    }

    @Test
    public void theEngineCopyIsTheContract() throws Exception {
        JsonNode c = contract();
        assertEquals(1, c.path("version").asInt());
        Map<String, String> expected = new LinkedHashMap<>();
        c.path("words").fields().forEachRemaining(e -> expected.put(e.getKey(), e.getValue().asText()));
        Map<String, String> actual = new LinkedHashMap<>();
        ModeVocabulary.words().forEach((w, cls) -> actual.put(w, cls.name()));
        assertEquals("words and classes", new java.util.TreeMap<>(expected), new java.util.TreeMap<>(actual));

        Set<String> classNames = new LinkedHashSet<>();
        c.path("classes").fieldNames().forEachRemaining(classNames::add);
        assertEquals(ModeVocabulary.ModeClass.values().length, classNames.size());
        for (ModeVocabulary.ModeClass cls : ModeVocabulary.ModeClass.values()) {
            JsonNode declared = c.path("classes").path(cls.name());
            assertFalse("class " + cls + " is in the contract", declared.isMissingNode());
            assertEquals("automatic flag of " + cls, declared.path("automatic").asBoolean(), cls.automatic);
        }

        // the fallback, in the contract's order: a value that is no word but contains the text gets the class
        JsonNode fallback = c.path("fallback").path("contains");
        assertEquals(2, fallback.size());
        for (JsonNode f : fallback) {
            String probe = "X-" + f.path("text").asText() + "-Y";
            assertEquals(probe, f.path("class").asText(), String.valueOf(ModeVocabulary.classify(probe)));
        }
        assertEquals("AUTO wins over CASCADE (contract order)", ModeVocabulary.ModeClass.AUTOMATIC, ModeVocabulary.classify("AUTO-CASCADE"));
    }

    @Test
    public void noAnswerOfBeforeChangesExceptRcas() throws Exception {
        List<String> probes = probes(contract());
        int checked = 0;
        List<String> changed = new ArrayList<>();
        for (String probe : probes) {
            CplmNormalizedSample s = new CplmNormalizedSample();
            s.mode = probe;
            boolean now = s.isAutoMode();
            assertEquals("ModeVocabulary.isAutomatic and the sample agree for [" + probe + "]", now, ModeVocabulary.isAutomatic(probe));
            if (now != oldIsAuto(probe)) changed.add(probe);
            checked++;
        }
        assertTrue("probes checked: " + checked, checked > 100);
        Set<String> allowed = Set.of("RCAS", "rcas", " RCAS ", "RCAS\t");
        assertEquals("the only inputs whose automatic answer changed", allowed, new LinkedHashSet<>(changed));
        assertTrue(ModeVocabulary.isAutomatic("RCAS"));
        System.out.println("MODE_VOCABULARY_ENGINE probes=" + checked + " changed=" + changed);
    }

    @Test
    public void theSystemResponseCaptureRuleIsUnchanged() throws Exception {
        List<String> probes = probes(contract());
        List<Set<String>> configs = List.of(Set.of("AUT"), Set.of("AUT", "CAS"), Set.of("AUT", "CAS", "SUP"),
                Set.of("AUT", "CAS", "SUP", "RSP", "DDC", "NORMAL", "NORM"));
        int checked = 0;
        for (Set<String> modes : configs) {
            ResponseJobConfig cfg = new ResponseJobConfig();
            cfg.captureModes = new java.util.HashSet<>(modes);
            for (String probe : probes) {
                assertEquals("capturesIn [" + probe + "] under " + modes, oldCapturesIn(probe, modes), cfg.capturesIn(probe));
                checked++;
            }
        }
        System.out.println("MODE_VOCABULARY_RESPONSE probes=" + checked);
    }

    @Test
    public void theSystemResponseSpellingsBelongToOneClassEach() {
        // canonicalMode collapses spellings to AUT / CAS / SUP; each group must sit in one contract class
        Map<String, ModeVocabulary.ModeClass> groups = Map.of("AUT", ModeVocabulary.ModeClass.AUTOMATIC,
                "CAS", ModeVocabulary.ModeClass.CASCADE, "SUP", ModeVocabulary.ModeClass.SUPERVISORY);
        for (String w : ModeVocabulary.words().keySet()) {
            String canonical = ResponseJobConfig.canonicalMode(w);
            assertNotNull(canonical);
            ModeVocabulary.ModeClass group = groups.get(canonical);
            if (group != null) assertEquals(w + " -> " + canonical, group, ModeVocabulary.words().get(w));
        }
        for (String manual : ModeVocabulary.notAutomaticWords()) {
            ResponseJobConfig cfg = new ResponseJobConfig();
            cfg.captureModes = new java.util.HashSet<>(Set.of(manual, "AUT"));
            assertFalse("a not-automatic word never captures: " + manual, cfg.capturesIn(manual));
        }
    }
}
