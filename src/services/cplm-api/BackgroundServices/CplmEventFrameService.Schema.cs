// The self-healing DDL of analytics.cplm_event_frames, run once per process before the consumer subscribes (moved out of
// CplmEventFrameService.cs unchanged for the 500-line rule, with CHG-343's pair columns added at the end).
using Dapper;

namespace Traverse.CplmApi.BackgroundServices;

public sealed partial class CplmEventFrameService
{
    private async Task EnsureSchemaAsync(CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref _schemaEnsured, 1, 0) != 0) return;
        try
        {
            await using var conn = await _dataSource.OpenConnectionAsync(ct);
            await conn.ExecuteAsync("""
                CREATE SCHEMA IF NOT EXISTS analytics;
                CREATE TABLE IF NOT EXISTS analytics.cplm_event_frames (
                    id BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                    loop_id VARCHAR(256) NOT NULL,
                    window_kind VARCHAR(16) NOT NULL,
                    family VARCHAR(64) NOT NULL,
                    opened_at TIMESTAMPTZ NOT NULL,
                    closed_at TIMESTAMPTZ,
                    peak_diagnosis VARCHAR(128) NOT NULL,
                    peak_confidence DOUBLE PRECISION NOT NULL DEFAULT 0,
                    last_diagnosis VARCHAR(128),
                    last_confidence DOUBLE PRECISION,
                    severity VARCHAR(32),
                    window_count INT NOT NULL DEFAULT 1,
                    ack_state VARCHAR(24) NOT NULL DEFAULT 'UNACKNOWLEDGED',
                    acked_by VARCHAR(128),
                    acked_at TIMESTAMPTZ,
                    shelve_until TIMESTAMPTZ,
                    note TEXT,
                    calculation_version VARCHAR(32),
                    dynamics_profile_version VARCHAR(32),
                    mirrored_alarm_id VARCHAR(128),
                    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW());
                -- v2.5 (1F.1): availability vs condition, support union, revision (53_cplm_v25 parity).
                ALTER TABLE analytics.cplm_event_frames
                    ADD COLUMN IF NOT EXISTS availability_state VARCHAR(16) NOT NULL DEFAULT 'OBSERVED',
                    ADD COLUMN IF NOT EXISTS condition_state VARCHAR(16) NOT NULL DEFAULT 'OPEN',
                    ADD COLUMN IF NOT EXISTS result_revision INT NOT NULL DEFAULT 1,
                    ADD COLUMN IF NOT EXISTS qualified_support_ms BIGINT NOT NULL DEFAULT 0,
                    ADD COLUMN IF NOT EXISTS support_until TIMESTAMPTZ,
                    ADD COLUMN IF NOT EXISTS close_reason VARCHAR(32);
                UPDATE analytics.cplm_event_frames SET condition_state = 'CLOSED'
                    WHERE closed_at IS NOT NULL AND condition_state = 'OPEN';
                CREATE UNIQUE INDEX IF NOT EXISTS uq_cplm_event_frames_open
                    ON analytics.cplm_event_frames (loop_id, window_kind, family) WHERE closed_at IS NULL;
                CREATE INDEX IF NOT EXISTS idx_cplm_event_frames_loop_time
                    ON analytics.cplm_event_frames (loop_id, opened_at DESC);
                CREATE INDEX IF NOT EXISTS idx_cplm_event_frames_open
                    ON analytics.cplm_event_frames (closed_at, ack_state) WHERE closed_at IS NULL;
                -- 42_cplm_event_frames_indexes.sql parity: every CPM read is
                -- lower(loop_id) = lower($1), which none of the above can serve —
                -- without these, a service-healed database seq-scans the events
                -- list on every 30s poll (the exact defect the script fixed).
                CREATE INDEX IF NOT EXISTS idx_cplm_event_frames_loop_lower
                    ON analytics.cplm_event_frames (lower(loop_id));
                CREATE INDEX IF NOT EXISTS idx_cplm_event_frames_loop_lower_opened
                    ON analytics.cplm_event_frames (lower(loop_id), opened_at DESC);
                -- CHG-032 (60_cplm_event_shelving.sql parity): the shelf's own lifecycle + action history.
                ALTER TABLE analytics.cplm_event_frames
                    ADD COLUMN IF NOT EXISTS shelf_state   VARCHAR(16) NOT NULL DEFAULT 'NONE',
                    ADD COLUMN IF NOT EXISTS shelved_by    VARCHAR(128),
                    ADD COLUMN IF NOT EXISTS shelved_at    TIMESTAMPTZ,
                    ADD COLUMN IF NOT EXISTS shelve_reason TEXT;
                CREATE INDEX IF NOT EXISTS idx_cplm_event_frames_shelved
                    ON analytics.cplm_event_frames (shelve_until) WHERE shelf_state = 'SHELVED';
                CREATE TABLE IF NOT EXISTS analytics.cplm_event_actions (
                    id        BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                    event_id  BIGINT      NOT NULL REFERENCES analytics.cplm_event_frames (id) ON DELETE CASCADE,
                    action    VARCHAR(24) NOT NULL
                              CHECK (action IN ('ACKNOWLEDGED', 'SHELVED', 'SHELVE_UPDATED', 'UNSHELVED', 'SHELVE_EXPIRED')),
                    actor     VARCHAR(128) NOT NULL,
                    at        TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                    until     TIMESTAMPTZ,
                    reason    TEXT);
                CREATE INDEX IF NOT EXISTS idx_cplm_event_actions_event
                    ON analytics.cplm_event_actions (event_id, at DESC);
                -- legacy shelves (ack_state = 'SHELVED') move to the shelf columns, history row included
                INSERT INTO analytics.cplm_event_actions (event_id, action, actor, at, until, reason)
                SELECT id, 'SHELVED', COALESCE(acked_by, 'unknown'), COALESCE(acked_at, updated_at), shelve_until, note
                FROM analytics.cplm_event_frames WHERE ack_state = 'SHELVED';
                UPDATE analytics.cplm_event_frames
                SET shelf_state = CASE WHEN shelve_until IS NOT NULL AND shelve_until > NOW() THEN 'SHELVED' ELSE 'EXPIRED' END,
                    shelved_by = acked_by, shelved_at = acked_at, shelve_reason = note, note = NULL,
                    ack_state = 'UNACKNOWLEDGED', acked_by = NULL, acked_at = NULL, updated_at = NOW()
                WHERE ack_state = 'SHELVED';
                -- CHG-033 (61_cplm_episode_capture.sql parity): captures at episode transitions. The
                -- EPISODE retention row is ops SQL (cpm-10a); the sweeper falls back to 90 days without it.
                ALTER TABLE analytics.cplm_event_frames
                    ADD COLUMN IF NOT EXISTS capture_count INT NOT NULL DEFAULT 0;
                CREATE TABLE IF NOT EXISTS analytics.cplm_episode_capture (
                    episode_id    BIGINT      NOT NULL REFERENCES analytics.cplm_event_frames (id) ON DELETE CASCADE,
                    method_run_id UUID        NOT NULL,
                    kind          VARCHAR(16) NOT NULL CHECK (kind IN ('OPEN', 'ESCALATE', 'CLOSE')),
                    captured_at   TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                    PRIMARY KEY (episode_id, method_run_id));
                CREATE INDEX IF NOT EXISTS ix_cplm_episode_capture_run ON analytics.cplm_episode_capture (method_run_id);
                CREATE INDEX IF NOT EXISTS ix_cplm_episode_capture_at  ON analytics.cplm_episode_capture (captured_at);
                -- CHG-034 (62_cplm_episode_debounce.sql parity): a different family is a candidate until it has held.
                ALTER TABLE analytics.cplm_event_frames
                    ADD COLUMN IF NOT EXISTS candidate_family  VARCHAR(64),
                    ADD COLUMN IF NOT EXISTS candidate_windows INT NOT NULL DEFAULT 0;
                -- CHG-343 (78_cplm_loop_types_phase4.sql / cpm-30 parity): the cascade pair problem an episode is counted for.
                ALTER TABLE analytics.cplm_event_frames
                    ADD COLUMN IF NOT EXISTS structure_id      UUID,
                    ADD COLUMN IF NOT EXISTS pair_cause        TEXT,
                    ADD COLUMN IF NOT EXISTS cause_loop_id     TEXT,
                    ADD COLUMN IF NOT EXISTS affected_loop_ids TEXT[],
                    ADD COLUMN IF NOT EXISTS partner_loop_id   TEXT;
                -- CHG-422 (80_cplm_loop_types_r02.sql / cpm-32 parity): the partner an open episode's finding moved to.
                ALTER TABLE analytics.cplm_event_frames
                    ADD COLUMN IF NOT EXISTS linked_loop_id    TEXT;
                -- CHG-456 (82_cplm_event_window_count.sql parity): end of the window counted last in window_count.
                ALTER TABLE analytics.cplm_event_frames
                    ADD COLUMN IF NOT EXISTS counted_until     TIMESTAMPTZ;
                -- CHG-375: an index left INVALID by a failed concurrent build (cpm-30 under lock_timeout) is dropped and rebuilt;
                -- IF NOT EXISTS alone would keep the invalid one for good
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM pg_index i JOIN pg_class c ON c.oid = i.indexrelid JOIN pg_namespace n ON n.oid = c.relnamespace
                               WHERE n.nspname = 'analytics' AND c.relname = 'idx_cplm_event_frames_affected' AND NOT i.indisvalid) THEN
                        DROP INDEX analytics.idx_cplm_event_frames_affected;
                    END IF;
                END $$;
                CREATE INDEX IF NOT EXISTS idx_cplm_event_frames_affected
                    ON analytics.cplm_event_frames USING gin (affected_loop_ids) WHERE affected_loop_ids IS NOT NULL;
                """);
            _logger.LogInformation("CPLM event-frame schema ensured");
        }
        catch { Interlocked.Exchange(ref _schemaEnsured, 0); throw; }
    }
}
