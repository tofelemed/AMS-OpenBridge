using Traverse.CplmApi.BackgroundServices;

namespace Traverse.CplmApi.Data;

/// <summary>
/// CHG-235 (data-gap backfill, Tasks 4.1 / 4.1b) - the statements behind the episode rebuild of a recalculated range, run by
/// <see cref="Services.Backfill.BackfillEpisodeStore"/>. Episodes: analytics.cplm_event_frames (the live frame service's
/// table; user actions in cplm_event_actions, script 60, and investigation_reference.event_id, script 63). Gate rows are named
/// by (loop, kind, window_end) or by analysis_run_id with a window_end range. No DDL: the run's state rides in the BACKFILL
/// analysis_run manifest (episodes_state PENDING -> DONE, with the counts), and an episode kept only for its user actions that
/// was still open is closed and marked in its existing close_reason column (BackfillEpisodePlanner.NotSupportedReason); one
/// already closed keeps its own close_reason.
/// </summary>
public static class BackfillEpisodeSql
{
    /// <summary>DONE was published: the episodes are to rebuild. Only once - a backfill already rebuilt stays so.</summary>
    public const string MarkPending = """
        UPDATE analytics.analysis_run
        SET manifest = manifest || jsonb_build_object('episodes_state', 'PENDING')
        WHERE purpose = 'BACKFILL' AND manifest->>'backfill_id' = @id AND manifest->>'episodes_state' IS NULL
        """;

    /// <summary>The runs of the backfills whose episodes are still to rebuild.</summary>
    public const string Pending = """
        SELECT analysis_run_id, state, flink_job_id, created_at, error, manifest::text AS manifest
        FROM analytics.analysis_run
        WHERE purpose = 'BACKFILL' AND manifest->>'episodes_state' = 'PENDING'
        ORDER BY created_at
        """;

    /// <summary>The rebuild finished: the state and the counts go on every run of the backfill (Task 4.1b: also
    /// episodes_deleted and episodes_kept_user_actions, 0 in fill-gaps mode).</summary>
    public const string MarkRebuilt = """
        UPDATE analytics.analysis_run
        SET manifest = manifest || jsonb_build_object('episodes_state', @state, 'episodes_created', @created,
                'episodes_extended', @extended, 'episodes_closed', @closed, 'episodes_left', @left,
                'episodes_deleted', @deleted, 'episodes_kept_user_actions', @kept, 'episodes_at', now())
        WHERE purpose = 'BACKFILL' AND manifest->>'backfill_id' = @id
        """;

    /// <summary>The episode f carries a user action: acknowledged, shelved (or back from the shelf), a note, an action row
    /// (cplm_event_actions, script 60) or a linked loop note (investigation_reference.event_id, script 63).</summary>
    private const string HasUserActions = """
        (f.ack_state <> 'UNACKNOWLEDGED' OR f.shelf_state <> 'NONE' OR f.note IS NOT NULL
         OR EXISTS (SELECT 1 FROM analytics.cplm_event_actions a WHERE a.event_id = f.id)
         OR EXISTS (SELECT 1 FROM analytics.investigation_reference i WHERE i.event_id = f.id))
        """;

    /// <summary>The loops and window kinds the runs recalculated (rows carrying their ids; ix_cplm_gate_results_analysis_run).</summary>
    public const string RecalculatedSeries = """
        SELECT loop_id, window_kind, min(window_end) AS first_end
        FROM analytics.cplm_gate_results
        WHERE analysis_run_id = ANY(@ids) AND window_end >= @first AND window_end <= @last
          AND purpose = 'LIVE' AND source = 'flink'
        GROUP BY loop_id, window_kind
        ORDER BY loop_id, window_kind
        """;

    /// <summary>The episodes still open or closed since @from, with the user actions they carry and the newest dated one.</summary>
    public static readonly string Episodes = $"""
        SELECT f.id, f.family, f.opened_at, f.closed_at, f.peak_diagnosis, f.peak_confidence, f.last_diagnosis, f.last_confidence,
               f.severity, f.window_count, f.availability_state, f.condition_state, f.qualified_support_ms, f.support_until,
               f.result_revision, f.close_reason, f.candidate_family, f.candidate_windows,
               f.calculation_version, f.dynamics_profile_version,
               f.structure_id, f.pair_cause, f.cause_loop_id, f.affected_loop_ids, f.partner_loop_id, f.linked_loop_id, f.counted_until,
               {HasUserActions} AS has_actions,
               GREATEST(f.acked_at, f.shelved_at,
                        (SELECT max(a.at) FROM analytics.cplm_event_actions a WHERE a.event_id = f.id),
                        (SELECT max(i.created_at) FROM analytics.investigation_reference i WHERE i.event_id = f.id)) AS last_action_at
        FROM analytics.cplm_event_frames f
        WHERE f.loop_id = @loopId AND f.window_kind = @windowKind AND (f.closed_at IS NULL OR f.closed_at >= @from)
        ORDER BY f.opened_at, f.id
        """;

    /// <summary>
    /// The official row of each window from @from on (the newest LIVE / flink row, as BackfillGateSql.FindLive takes it), in
    /// window-end order - only the payload keys the live verdict parser reads (CplmEventFrameService.VerdictKeys), so a long
    /// range does not move whole payloads. Missing keys are left out, as they are absent from the payload.
    /// </summary>
    public static readonly string Verdicts = $"""
        SELECT DISTINCT ON (window_end) window_end,
               jsonb_strip_nulls(jsonb_build_object({VerdictProjection()}))::text AS verdict
        FROM analytics.cplm_gate_results
        WHERE loop_id = @loopId AND window_kind = @windowKind AND window_end >= @from
          AND purpose = 'LIVE' AND source = 'flink'
        ORDER BY window_end, created_at DESC
        """;

    /// <summary>A stored episode takes the replayed state. Never its loop, kind or family; user-action columns untouched.</summary>
    public const string Update = """
        UPDATE analytics.cplm_event_frames
        SET opened_at = @openedAt, closed_at = @closedAt, peak_diagnosis = @peak, peak_confidence = @peakConfidence,
            last_diagnosis = @last, last_confidence = @lastConfidence, severity = @severity, window_count = @windowCount,
            availability_state = @availability, condition_state = @condition, qualified_support_ms = @supportMs,
            support_until = @supportUntil, result_revision = @revision, close_reason = @closeReason,
            candidate_family = @candidateFamily, candidate_windows = @candidateWindows,
            calculation_version = COALESCE(@calcVersion, calculation_version),
            dynamics_profile_version = COALESCE(@profileVersion, dynamics_profile_version), updated_at = NOW(),
            structure_id = @structureId, pair_cause = @pairCause, cause_loop_id = @causeLoopId,
            affected_loop_ids = @affectedLoopIds, partner_loop_id = @partnerLoopId, linked_loop_id = @linkedLoopId,
            counted_until = @countedUntil
        WHERE id = @id AND loop_id = @loopId AND window_kind = @windowKind AND family = @family
        """;

    /// <summary>
    /// CHG-235 (Task 4.1b fix 1) - the episodes about to be deleted, locked in their own statement before anything else is
    /// written. Under READ COMMITTED a guard inside the DELETE sees only the snapshot its statement started with, and a loop note
    /// linked at that moment (investigation_reference.event_id: InvestigationStore.CreateAsync / LinkEventAsync never update the
    /// episode row) holds only the FOR KEY SHARE lock of its foreign-key check - the delete would wait for it, then go ahead and
    /// ON DELETE SET NULL would silently unlink the note. FOR UPDATE conflicts with FOR KEY SHARE: this statement waits for such a
    /// linker to commit, and the statements after it (<see cref="ActedOn"/>, <see cref="Delete"/>) take a fresh snapshot that
    /// sees the link. A link saved after this lock waits in its own foreign-key check and then fails with an error once the
    /// episode is gone - visible, never silent. Ordered by id so two lockers always take the rows in the same order.
    /// </summary>
    public const string LockForDelete = """
        SELECT id FROM analytics.cplm_event_frames
        WHERE id = ANY(@ids) AND loop_id = @loopId AND window_kind = @windowKind
        ORDER BY id
        FOR UPDATE
        """;

    /// <summary>CHG-235 (Task 4.1b fix 1): the locked episodes that carry a user action now (run after <see cref="LockForDelete"/>,
    /// links included). Any one rolls the loop's rebuild back; the next pass keeps it.</summary>
    public static readonly string ActedOn = $"""
        SELECT f.id FROM analytics.cplm_event_frames f
        WHERE f.id = ANY(@ids) AND {HasUserActions}
        ORDER BY f.id
        """;

    /// <summary>
    /// CHG-235 (Task 4.1b, RECALCULATE_ALL): an episode the recalculated results no longer support, or merged into another.
    /// Run only after <see cref="LockForDelete"/> and <see cref="ActedOn"/>; it repeats the user-action guard so it can never
    /// remove an episode that has one (0 rows rolls the loop's rebuild back; the next pass keeps it). Its evidence captures
    /// (cplm_episode_capture) go with it.
    /// </summary>
    public static readonly string Delete = $"""
        DELETE FROM analytics.cplm_event_frames f
        WHERE f.id = @id AND f.loop_id = @loopId AND f.window_kind = @windowKind AND NOT {HasUserActions}
        """;

    /// <summary>A new episode (or a part cut off by a split). No ON CONFLICT: a second open episode of the family is an error,
    /// which rolls the loop's rebuild back.</summary>
    public const string Insert = """
        INSERT INTO analytics.cplm_event_frames
            (loop_id, window_kind, family, opened_at, closed_at, peak_diagnosis, peak_confidence, last_diagnosis, last_confidence,
             severity, window_count, availability_state, condition_state, qualified_support_ms, support_until, result_revision,
             close_reason, candidate_family, candidate_windows, calculation_version, dynamics_profile_version,
             structure_id, pair_cause, cause_loop_id, affected_loop_ids, partner_loop_id, linked_loop_id, counted_until)
        VALUES
            (@loopId, @windowKind, @family, @openedAt, @closedAt, @peak, @peakConfidence, @last, @lastConfidence,
             @severity, @windowCount, @availability, @condition, @supportMs, @supportUntil, @revision,
             @closeReason, @candidateFamily, @candidateWindows, @calcVersion, @profileVersion,
             @structureId, @pairCause, @causeLoopId, @affectedLoopIds, @partnerLoopId, @linkedLoopId, @countedUntil)
        RETURNING id
        """;

    /// <summary>CHG-343: the cascade object travels without its state timeline (the pair stamp never reads it). CHG-458: "-" binds
    /// before "->", so without the parentheses PostgreSQL refused the query (42725) and no episode was rebuilt after a backfill;
    /// the CASE is for a cascade that is JSON null.</summary>
    private static string VerdictProjection() =>
        string.Join(", ", CplmEventFrameService.VerdictKeys.Select(k =>
            k == "cascade" ? $"'{k}', CASE WHEN jsonb_typeof(payload->'{k}') = 'object' THEN (payload->'{k}') - 'state_segments' END" : $"'{k}', payload->'{k}'"));
}
