-- ═══════════════════════════════════════════════════════════════════════════
-- 82_cplm_event_window_count.sql — the window count of an episode (CHG-456), in traverse_cplm.
--   * analytics.cplm_event_frames gains counted_until (TIMESTAMPTZ, nullable): the end of the window counted last in window_count.
--     The next window counted is the first one that starts at or after it, so the count rises once per disjoint window with a
--     finding. NULL = an episode stored before the column: cplm-api counts on from support_until.
-- Mirrors: migration/schema/03-traverse_cplm.sql (fresh plant) and cplm-api's start-up schema
-- (BackgroundServices/CplmEventFrameService.Schema.cs), which adds it on a live plant: no script to run there.
-- An older cplm-api ignores the column. Idempotent: IF NOT EXISTS. Needs 34_ (analytics.cplm_event_frames) first.
-- ═══════════════════════════════════════════════════════════════════════════

\c traverse_cplm

ALTER TABLE analytics.cplm_event_frames
    ADD COLUMN IF NOT EXISTS counted_until  timestamptz;     -- CHG-456: the next window counted starts at or after it
