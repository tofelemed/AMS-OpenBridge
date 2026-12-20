package com.ams.flink.cplm;

/**
 * CHG-444: a mark calculated again for samples that reach the Long job after their mark has already been due.
 *
 * <p>After a restore with a backlog, Flink's Kafka source creates a partition's watermark output only when that
 * partition delivers its first record, so the partitions read first drive the job's clock to their newest sample while
 * partitions not read yet hold nothing back. The mark timers of the loops on a later partition then fire on a memory
 * without the backlog (a partial record, or none below 32 samples), the timer chain skips ahead to the clock, and the
 * backlog arrives late. Before CHG-444 a late sample only joined the memory: the marks it belonged to were never
 * calculated again (lab 19 Dec 2026: marks 22:45 / 23:00 missing for the old keys, see the release notes).
 *
 * <p>A late sample now schedules its own mark again on a re-calculation timer one millisecond before the mark: chain
 * timers sit on the 15-minute grid, so the two never meet, and Flink keeps one timer per key and time, so a backlog of
 * one interval costs one re-calculation. The re-calculation emits the mark's slices from the memory as it is then and
 * never moves the timer chain. A slice that opens before the memory's horizon (the oldest time the memory surely still
 * holds) is left out, never emitted incomplete. An in-order feed has no late sample, so its output is unchanged.
 */
final class LongLateMarks {

    /** The mark grid: the chain timers fire every 15 minutes, on the grid. */
    static final long INTERVAL_MS = 15L * 60L * 1000L;

    private LongLateMarks() {
    }

    /** The mark a sample belongs to first: the next 15-minute mark after it (window end exclusive). */
    static long ownMark(long sampleTs) {
        return ((sampleTs / INTERVAL_MS) + 1) * INTERVAL_MS;
    }

    /** True for a re-calculation timer (off the grid); a chain timer sits on a mark. */
    static boolean isRecalcTimer(long timerTs) {
        return Math.floorMod(timerTs, INTERVAL_MS) != 0;
    }

    /** The mark a re-calculation timer stands for. */
    static long markOf(long recalcTimerTs) {
        return recalcTimerTs + 1;
    }

    /**
     * The re-calculation timer a sample needs, or null.
     *
     * @param sampleTs  the sample's event time
     * @param chainNext the loop's pending chain timer (next-timer-ts); null = no chain yet, the caller starts one
     * @param watermark the operator's clock
     * @param horizonMs the oldest time the loop's memory surely still holds
     * @return the timer one millisecond before the sample's own mark when that mark is at or behind the clock (it fired or
     * was skipped without the sample), is not the chain's pending timer (that one will include the sample) and its 4 h
     * slice is still complete in memory; else null
     */
    static Long recalcTimer(long sampleTs, Long chainNext, long watermark, long horizonMs) {
        long mark = ownMark(sampleTs);
        if (chainNext == null || mark >= chainNext || mark > watermark) return null;
        if (mark - LongMarkCalculator.WINDOW_4H_MS < horizonMs) return null;
        return mark - 1;
    }

    /**
     * The memory's horizon: the highest eviction bound applied so far, or - for a key restored from an older jar's
     * state, which did not record it - the bound of the chain's last possible firing (the chain fires at most at
     * {@code chainNext - 15 min}), which is never older than the real one.
     */
    static long horizon(Long stored, long chainNext, long retentionMs) {
        return stored != null ? stored : chainNext - INTERVAL_MS - retentionMs;
    }

    /** A re-calculated slice is emitted only when its window opens at or after the horizon: complete in memory. */
    static boolean complete(CplmLongDiagnosticsResult r, long horizonMs) {
        return r.windowStartMs >= horizonMs;
    }
}
