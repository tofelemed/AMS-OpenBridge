package com.ams.flink.cplm;

import org.apache.flink.streaming.api.CheckpointingMode;
import org.apache.flink.streaming.api.environment.CheckpointConfig;
import org.apache.flink.streaming.api.environment.StreamExecutionEnvironment;
import org.junit.Test;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertTrue;

/**
 * v2.10.1 savepoint rehearsal (lab, 30 Nov): the Long job, restored from a savepoint with a 10 h backlog, never completed
 * a checkpoint - each one expired at 600 s behind the mark timers, the job restarted from the savepoint and looped. The
 * Short job had the same loop at Marun (CHG-038). Long now survives a backlog the same way, with its cadence unchanged.
 */
public class LongCheckpointingTest {

    @Test
    public void checkpointingSurvivesABacklogInsteadOfLoopingOnIt() {
        StreamExecutionEnvironment env = StreamExecutionEnvironment.getExecutionEnvironment();
        CplmLongDiagnosticsStreamJob.configureCheckpointing(env);
        CheckpointConfig c = env.getCheckpointConfig();
        assertEquals(300_000L, c.getCheckpointInterval());                       // unchanged cadence
        assertEquals(CheckpointingMode.EXACTLY_ONCE, c.getCheckpointingMode());   // the Kafka sink's guarantee
        assertEquals(120_000L, c.getMinPauseBetweenCheckpoints());
        assertEquals(900_000L, c.getCheckpointTimeout());                         // 15 min, was 10
        assertTrue("an expired checkpoint must not fail the job", c.getTolerableCheckpointFailureNumber() >= 100);
        assertTrue("the barrier must overtake a backlog", c.isUnalignedCheckpointsEnabled());
        assertEquals(30_000L, c.getAlignedCheckpointTimeout().toMillis());        // aligned first, unaligned after 30 s
        // kept for Long: the savepoint procedure's fallback (option A2) restores from a retained Long checkpoint
        assertEquals(CheckpointConfig.ExternalizedCheckpointCleanup.RETAIN_ON_CANCELLATION, c.getExternalizedCheckpointCleanup());
    }
}
