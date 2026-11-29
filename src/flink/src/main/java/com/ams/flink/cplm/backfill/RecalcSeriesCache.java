package com.ams.flink.cplm.backfill;

import com.ams.flink.cplm.CplmNormalizedSample;

import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;

/**
 * CHG-239 (Task 3.6): a bounded, least-recently-used cache of decoded historian series, one per subtask, so a series that
 * several loops of a run need (its own loop, and every loop that lists it as a peer) is read from the historian once.
 * Key: the loop id - every cached read is the run's one range, read-from to last mark (the System Response warm-up read is
 * another range and never goes through here).
 *
 * <p><b>Samples are never shared.</b> The walk mutates the samples it is given ({@link RecalcWalk#run} stamps site, asset
 * id, configured peers and revision on the loop's own samples; {@link RecalcWalk#memory} stamps the grid on every sample
 * it keeps). The cache therefore keeps the series exactly as read and hands out a deep copy per use
 * ({@link #copyOf}), so a loop processed after its peer sees what a fresh read would have given it.
 *
 * <p>{@code capacity} 0 = off: every call reads, nothing is kept, the read list itself is returned (the behaviour before 3.6).
 * Not thread-safe: one operator instance, one thread.
 */
final class RecalcSeriesCache {
    /** A historian read of one series. */
    interface Loader {
        List<CplmNormalizedSample> load() throws Exception;
    }

    private final int capacity;
    private final LinkedHashMap<String, List<CplmNormalizedSample>> held = new LinkedHashMap<>(16, 0.75f, true);
    private long hits;
    private long misses;

    RecalcSeriesCache(int capacity) {
        this.capacity = Math.max(0, capacity);
    }

    /** The series of {@code loopId}: from the cache (a copy) or from {@code loader} (then kept, the oldest evicted past the bound). */
    List<CplmNormalizedSample> get(String loopId, Loader loader) throws Exception {
        if (capacity == 0) {
            misses++;
            return loader.load();
        }
        List<CplmNormalizedSample> cached = held.get(loopId);
        if (cached != null) {
            hits++;
            return copies(cached);
        }
        misses++;
        List<CplmNormalizedSample> read = loader.load();               // a failed read (row limit) keeps nothing
        held.put(loopId, read);
        while (held.size() > capacity) {
            java.util.Iterator<Map.Entry<String, List<CplmNormalizedSample>>> eldest = held.entrySet().iterator();
            eldest.next();
            eldest.remove();
        }
        return copies(read);
    }

    /** Drops every held series (the next component's loops share nothing with the last one's). */
    void clear() {
        held.clear();
    }

    int size() {
        return held.size();
    }

    long hits() {
        return hits;
    }

    long misses() {
        return misses;
    }

    static List<CplmNormalizedSample> copies(List<CplmNormalizedSample> series) {
        List<CplmNormalizedSample> out = new ArrayList<>(series.size());
        for (CplmNormalizedSample s : series) out.add(copyOf(s));
        return out;
    }

    /** Every field, the way the historian read set it (CplmNormalizedSample.peerCopy leaves some out). */
    static CplmNormalizedSample copyOf(CplmNormalizedSample s) {
        if (s == null) return null;
        CplmNormalizedSample c = new CplmNormalizedSample();
        c.loopId = s.loopId;
        c.eventTsMs = s.eventTsMs;
        c.ingestTsMs = s.ingestTsMs;
        c.pv = s.pv;
        c.sp = s.sp;
        c.op = s.op;
        c.vp = s.vp;
        c.p = s.p;
        c.i = s.i;
        c.d = s.d;
        c.mode = s.mode;
        c.quality = s.quality;
        c.isValid = s.isValid;
        c.historical = s.historical;
        c.invalidReason = s.invalidReason;
        c.loopType = s.loopType;
        c.assetUuid = s.assetUuid;
        c.site = s.site;
        c.dynamicClassOverride = s.dynamicClassOverride;
        c.resolvedProfile = s.resolvedProfile;
        c.peerOfLoopId = s.peerOfLoopId;
        c.configuredPeers = s.configuredPeers == null ? null : new ArrayList<>(s.configuredPeers);
        c.relationshipRevision = s.relationshipRevision;
        c.schemaVersion = s.schemaVersion;
        c.bindingRevision = s.bindingRevision;
        c.gridSeconds = s.gridSeconds;
        c.roles = s.roles == null ? null : new LinkedHashMap<>(s.roles);
        return c;
    }
}
