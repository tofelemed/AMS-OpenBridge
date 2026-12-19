package com.ams.flink.cplm.fusion;

import java.util.ArrayList;
import java.util.Comparator;
import java.util.List;

/**
 * CHG-421 (SME review R02 15.1 / 15.5 / T39, items M6 and L6): the per-window-kind family history that temporal persistence
 * counts, as DISJOINT evaluation intervals. Sliding windows overlap (a 12 h window every 15 minutes): the same five seconds
 * reused by overlapping windows are not independent experiments, so only windows that do not overlap each other or the
 * current window are votes.
 *
 * <p>Entry format (the Fusion job's {@code family-history-by-kind} MapState keeps {@code List<String>}, so the state type does
 * not change): {@code family|windowStartMs|windowEndMs}. An entry without an interval (written before CHG-421) cannot be placed
 * in time: it is never a vote and is dropped at the next write.
 *
 * <p>Counting ({@link #agreeing}): from the current window back, the newest kept window that ENDS at or before the boundary is
 * the next disjoint interval (a vote for the current family when its family matches; a NONE window is a disjoint interval that
 * disagrees); its start becomes the next boundary; at most {@code windows - 1} prior intervals, all within
 * {@code (windows - 1) x window size} before the current start (so with the defaults, 3 windows / 2 agree on a 12 h kind, a
 * finding must stand in two of the three disjoint 12 h intervals of the last 36 h - the profile's G15.episode_persistence_s).
 *
 * <p>Duplicate input, a re-fired window and a checkpoint replay re-deliver a window already in the history: it overlaps the
 * current window (never a second vote) and {@link #next} replaces its entry (one entry per window), so they add no vote.
 */
public final class PersistenceHistory {
    private static final String SEP = "|";
    /** Safety bound on the kept entries per kind (a 24 h kind every 15 minutes over two windows needs 193). */
    static final int MAX_ENTRIES = 512;

    private PersistenceHistory() {
    }

    /** One history entry. */
    public static final class Entry {
        public final String family;
        public final long startMs;
        public final long endMs;

        Entry(String family, long startMs, long endMs) {
            this.family = family;
            this.startMs = startMs;
            this.endMs = endMs;
        }
    }

    public static String encode(String family, long startMs, long endMs) {
        return (family == null ? "NONE" : family) + SEP + startMs + SEP + endMs;
    }

    /** The entry of {@code s}; null for a legacy entry (no interval) or an unreadable one. */
    public static Entry decode(String s) {
        if (s == null) return null;
        int b = s.lastIndexOf(SEP);
        int a = b > 0 ? s.lastIndexOf(SEP, b - 1) : -1;
        if (a <= 0) return null;
        try {
            long start = Long.parseLong(s.substring(a + 1, b));
            long end = Long.parseLong(s.substring(b + 1));
            return end > start ? new Entry(s.substring(0, a), start, end) : null;
        } catch (NumberFormatException e) {
            return null;
        }
    }

    /**
     * The agreeing windows for {@code family} over the current window {@code [startMs, endMs)} and at most {@code windows - 1}
     * disjoint prior intervals of {@code prior}: 1 (the current window) plus the prior intervals whose family matches.
     */
    public static int agreeing(String family, long startMs, long endMs, List<String> prior, int windows) {
        int agree = 1;
        if (prior == null || prior.isEmpty() || windows <= 1) return agree;
        long size = Math.max(1L, endMs - startMs);
        long floor = startMs - (long) (windows - 1) * size;
        List<Entry> entries = sortedNewestEndFirst(prior);
        long boundary = startMs;
        int slots = 1;
        for (Entry e : entries) {
            if (slots >= windows) break;
            if (e.endMs > boundary) continue;                                 // overlaps the current or the last counted window
            if (e.startMs < floor) continue;                                  // older than the span the windows may cover
            slots++;
            if (family.equals(e.family)) agree++;
            boundary = e.startMs;
        }
        return agree;
    }

    /**
     * The history after the current window: {@code prior} without legacy entries, without the entry of this very window
     * (a re-fire replaces it) and without entries older than the persistence span, plus this window's entry.
     */
    public static List<String> next(List<String> prior, String family, long startMs, long endMs, int windows) {
        long size = Math.max(1L, endMs - startMs);
        long floor = startMs - (long) Math.max(1, windows - 1) * size;
        List<String> out = new ArrayList<>();
        if (prior != null) {
            for (String s : prior) {
                Entry e = decode(s);
                if (e == null || (e.startMs == startMs && e.endMs == endMs) || e.startMs < floor) continue;
                out.add(s);
            }
        }
        out.add(encode(family, startMs, endMs));
        while (out.size() > MAX_ENTRIES) out.remove(0);
        return out;
    }

    private static List<Entry> sortedNewestEndFirst(List<String> prior) {
        List<Entry> out = new ArrayList<>();
        for (String s : prior) {
            Entry e = decode(s);
            if (e != null) out.add(e);
        }
        out.sort(Comparator.comparingLong((Entry e) -> e.endMs).reversed());
        return out;
    }
}
