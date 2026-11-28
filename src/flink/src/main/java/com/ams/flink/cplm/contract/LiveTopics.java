package com.ams.flink.cplm.contract;

import java.util.Arrays;
import java.util.Collection;
import java.util.Collections;
import java.util.LinkedHashSet;
import java.util.Set;

/**
 * CHG-231 / CHG-235 (data-gap backfill, final review C): the guard on every backfill topic argument. A backfill path
 * reads or writes its own topic only - never a topic the live stack uses (live jobs and services read those, and a
 * backfill record there would corrupt them), and never another backfill path's topic. A name outside the catalogue
 * (a lab or test topic) is allowed.
 */
public final class LiveTopics {
    /** Every topic the live stack reads or writes for itself (the {@link CplmTopics} catalogue). */
    public static final Set<String> LIVE = Collections.unmodifiableSet(new LinkedHashSet<>(Arrays.asList(
            CplmTopics.LOOP_SAMPLES, CplmTopics.SHORT_FEATURES, CplmTopics.LONG_FEATURES, CplmTopics.GATE_RESULTS,
            CplmTopics.LIVE_LOOP_METRICS, CplmTopics.METADATA_UPDATES, CplmTopics.PARAMETER_SET, CplmTopics.CONDITION_EVENTS,
            CplmTopics.GATE_EVIDENCE, CplmTopics.INSTRUMENT_HEALTH, CplmTopics.INSTRUMENT_HEALTH_CONTEXT,
            CplmTopics.RESPONSE_RESULTS, CplmTopics.GATE_CONFIG, CplmTopics.GATE_CONFIG_ACKS,
            CplmTopics.EVALUATION_REQUESTS, CplmTopics.EVALUATION_STATUS)));
    /** The backfill topics, each with one producer and its own readers. */
    public static final Set<String> BACKFILL = Collections.unmodifiableSet(new LinkedHashSet<>(Arrays.asList(
            CplmTopics.LOOP_SAMPLES_BACKFILL, CplmTopics.BACKFILL_RUNS, CplmTopics.CONDITION_BACKFILL,
            CplmTopics.RESPONSE_RESULTS_BACKFILL)));

    private LiveTopics() {
    }

    /**
     * Refuses {@code topic} for the argument {@code arg} when it is one of {@code alsoLive} (the job's own configured live
     * topics, whatever their names), or a catalogued live or backfill topic other than those in {@code allowed} (the
     * argument's own topic; for the evidence topic, the live evidence topic it is meant for).
     */
    public static void refuse(String arg, String topic, Collection<String> allowed, String... alsoLive) {
        if (topic == null) return;
        boolean live = Arrays.asList(alsoLive).contains(topic) || (LIVE.contains(topic) && !allowed.contains(topic));
        if (live) {
            throw new IllegalArgumentException(arg + " " + topic + " is a live topic: a backfill path never uses a live topic"
                    + " (live jobs and services read it, and backfill records there would corrupt them)");
        }
        if (BACKFILL.contains(topic) && !allowed.contains(topic)) {
            throw new IllegalArgumentException(arg + " " + topic + " is another backfill path's topic: each backfill topic has"
                    + " one producer and its own readers");
        }
    }
}
