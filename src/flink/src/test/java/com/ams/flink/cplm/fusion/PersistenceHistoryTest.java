package com.ams.flink.cplm.fusion;

import org.junit.Test;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.List;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertNull;

/**
 * CHG-421 (SME review R02 15.1 / 15.5, acceptance test T39; items M6 and L6): persistence votes are disjoint evaluation
 * intervals; overlapping sliding windows, a re-fired window and a replayed duplicate are never extra votes.
 */
public class PersistenceHistoryTest {
    private static final long H = 3_600_000L;
    private static final long M15 = 15 * 60_000L;

    private static String e(String family, long end) {
        return PersistenceHistory.encode(family, end - 12 * H, end);
    }

    @Test
    public void overlappingWindowsAreOneVote() {
        long end = 100 * H;
        // the 1/5/10/15/30/60-minute point of R02: the same data reused by sliding windows - here 12 h windows every 15 minutes
        List<String> prior = Arrays.asList(e("stiction", end - 3 * M15), e("stiction", end - 2 * M15), e("stiction", end - M15));
        assertEquals(1, PersistenceHistory.agreeing("stiction", end - 12 * H, end, prior, 3));
    }

    @Test
    public void disjointWindowsAreVotes() {
        long end = 100 * H;
        List<String> prior = Arrays.asList(e("stiction", end - 24 * H), e("stiction", end - 12 * H), e("stiction", end - M15));
        assertEquals("two disjoint prior intervals agree", 3, PersistenceHistory.agreeing("stiction", end - 12 * H, end, prior, 3));
        assertEquals("only windows - 1 prior intervals are read", 2, PersistenceHistory.agreeing("stiction", end - 12 * H, end, prior, 2));
        List<String> clear = Arrays.asList(e(PersistenceHistory.CLEAR, end - 12 * H), e("stiction", end - 12 * H - M15));
        assertEquals("the newest disjoint interval found nothing: it is the vote, the older overlapping one is not",
                1, PersistenceHistory.agreeing("stiction", end - 12 * H, end, clear, 2));
    }

    @Test
    public void l6_aRefiredOrDuplicatedWindowAddsNoVoteAndNoEntry() {
        long end = 100 * H;
        List<String> h = PersistenceHistory.next(null, "stiction", end - 12 * H, end, 3);
        assertEquals("the same window again overlaps itself", 1, PersistenceHistory.agreeing("stiction", end - 12 * H, end, h, 3));
        List<String> again = PersistenceHistory.next(h, "stiction", end - 12 * H, end, 3);
        assertEquals("a re-fire replaces its own entry", h, again);
        List<String> corrected = PersistenceHistory.next(again, PersistenceHistory.CLEAR, end - 12 * H, end, 3);
        assertEquals("a corrected re-fire supersedes the earlier result", Collections.singletonList(e(PersistenceHistory.CLEAR, end)), corrected);
    }

    @Test
    public void aWindowThatCouldNotBeJudgedIsNoVote_theLastCompleteOnesCount() {
        long end = 200 * H;
        // a finding, then 40 h of windows with missing data (no entry), now a complete window again
        List<String> h = PersistenceHistory.next(null, "oscillation", end - 64 * H, end - 52 * H, 3);
        for (long t = end - 52 * H + M15; t < end; t += M15) h = PersistenceHistory.next(h, null, t - 12 * H, t, 3);
        assertEquals("a window that could not be judged leaves no entry", 1, h.size());
        assertEquals(2, PersistenceHistory.agreeing("oscillation", end - 12 * H, end, h, 3));
        // a re-fire that can no longer be judged takes its own entry away
        assertEquals(Collections.emptyList(), PersistenceHistory.next(h, null, end - 64 * H, end - 52 * H, 3));
    }

    @Test
    public void theLookBackEndsAfter96Hours() {
        long end = 200 * H;
        assertEquals(96 * H, PersistenceHistory.LOOK_BACK_MS);
        String in = PersistenceHistory.encode("effort", end - 96 * H, end - 84 * H);
        String out = PersistenceHistory.encode("effort", end - 96 * H - M15, end - 84 * H - M15);
        assertEquals(2, PersistenceHistory.agreeing("effort", end - 12 * H, end, Collections.singletonList(in), 3));
        assertEquals(1, PersistenceHistory.agreeing("effort", end - 12 * H, end, Collections.singletonList(out), 3));
        assertEquals("kept as long as it can be a vote", Arrays.asList(in, e("effort", end)),
                PersistenceHistory.next(Arrays.asList(out, in), "effort", end - 12 * H, end, 3));
        // more windows than fit into 96 h (a longer G15.episode_persistence_s): the look-back is theirs
        assertEquals(2, PersistenceHistory.agreeing("effort", end - 12 * H, end, Collections.singletonList(out), 9));
    }

    @Test
    public void beforeThisRuleNoneAlsoMeantMissingData_soItIsNoVote() {
        long end = 100 * H;
        List<String> prior = Arrays.asList(e("NONE", end - 12 * H), e("stiction", end - 12 * H - M15));
        assertEquals(2, PersistenceHistory.agreeing("stiction", end - 12 * H, end, prior, 3));
        assertEquals(Collections.singletonList(e("stiction", end)), PersistenceHistory.next(
                Collections.singletonList(e("NONE", end - 12 * H)), "stiction", end - 12 * H, end, 3));
    }

    @Test
    public void legacyEntriesAreNeverVotesAndAreDropped() {
        long end = 100 * H;
        List<String> legacy = Arrays.asList("stiction", "stiction");
        assertEquals(1, PersistenceHistory.agreeing("stiction", end - 12 * H, end, legacy, 3));
        assertEquals(Collections.singletonList(e("stiction", end)), PersistenceHistory.next(legacy, "stiction", end - 12 * H, end, 3));
        assertNull(PersistenceHistory.decode("stiction"));
        assertNull(PersistenceHistory.decode("x|5|5"));
    }

    @Test
    public void theHistoryKeepsTheLookBackOnly() {
        long end = 200 * H;
        List<String> h = new ArrayList<>();
        for (long t = end - 150 * H; t <= end; t += M15) h = PersistenceHistory.next(h, "stiction", t - 12 * H, t, 3);
        // entries whose window lies within the 96 h that end with the newest window
        PersistenceHistory.Entry oldest = PersistenceHistory.decode(h.get(0));
        assertEquals(end - 96 * H, oldest.startMs);
        assertEquals(84 * 4 + 1, h.size());
        assertEquals("the next disjoint window finds two disjoint prior intervals in the span",
                3, PersistenceHistory.agreeing("stiction", end, end + 12 * H, h, 3));
    }
}
