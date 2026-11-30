// F2 (v2.10.1): the screen follows the engines' answers. A Flink start re-reads the gate-config topic and every engine answers
// each version again; before, a NACK that came after ACTIVE_VERIFIED overwrote the old ACK row and changed nothing, so a
// version the engines no longer applied still showed as active. Now:
// C1  a NACK on the scope's CURRENT version (and any NACK while PROBING) fails the deployment with a plain reason and removes
//     its config_active row - the scope then shows the settings above it, as the engine runs (the engine's rejected slot, F4);
// C2  a failed or partial version whose APPLY was sent comes back by itself (PROBING, then ProbeAsync verifies and audits it)
//     once every required engine applied it again and no later deployment of the scope was created.
// The raw engine reasons stay on cpm.config_worker_ack and go into the CONFIG_REJECTED audit. No new state, table or column.
using System.Globalization;
using System.Text.RegularExpressions;
using Dapper;
using Npgsql;

namespace Traverse.CplmApi.Services.Config;

public sealed partial class ConfigDeploymentService
{
    private const string DeployCorrected = "Deploy a corrected version.";
    // fix round 1 (I1): never "deploy it again" - after the 72 h approval expiry the same version can be neither deployed nor
    // approved again (ACTIVATION_FAILED); a new change with the same settings and its own approval always works
    private const string SameSettingsAgain = "Start a new change with the same settings and submit it for approval.";
    private const string ReplacedFirst = "A newer version of these settings was confirmed first. No action needed.";
    private const string CouldNotApply = "the engines could not apply it";

    /// <summary>The engine's reason codes (the text before ':' of each "; "-joined part) in plain words, with what to do next.</summary>
    private static readonly IReadOnlyDictionary<string, (string Cause, string Then)> PlainCauses = new Dictionary<string, (string, string)>(StringComparer.Ordinal)
    {
        ["CATALOGUE_CHANGED"] = ("this software version changed the list of settings", DeployCorrected),
        ["CATALOGUE_MISMATCH"] = ("this software version changed the list of settings", DeployCorrected),   // the v2.10.0 jar's wording
        ["UNKNOWN_PROPERTY"] = ("a setting it uses no longer exists", DeployCorrected),
        ["OUT_OF_BOUNDS"] = ("a value is outside what this software version allows", DeployCorrected),
        ["TYPE"] = ("a value is outside what this software version allows", DeployCorrected),
        ["ENUM"] = ("a value is outside what this software version allows", DeployCorrected),
        ["UNSIGNED"] = ("the engines could not confirm who sent it (security key)", SameSettingsAgain),
        ["PARSE_ERROR"] = ("the engines could not read it", SameSettingsAgain),
    };

    private static readonly Regex ReasonCode = new(@"(?:^|;\s*)([A-Z][A-Z_]*):", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>answers(d): per (job, subtask), the newest answer over both phases by received_at (APPLY wins a tie).</summary>
    internal static IReadOnlyList<WorkerAckView> Answers(IEnumerable<WorkerAckView> acks) => acks
        .GroupBy(a => (a.JobName, a.SubtaskIndex))
        .Select(g => g.OrderByDescending(a => a.ReceivedAt).ThenByDescending(a => a.Phase == "APPLY").First())
        .ToList();

    /// <summary>stopped(d): the answers that are a NACK.</summary>
    internal static IReadOnlyList<WorkerAckView> Stopped(IEnumerable<WorkerAckView> acks) =>
        Answers(acks).Where(a => a.Status == "NACK").OrderBy(a => a.ReceivedAt).ToList();

    /// <summary>
    /// current(d): the scope's config_active row names the deployment; or the scope has no row (CHG-223: a verified "use the
    /// plant-wide settings" version deletes it) and the deployment is the scope's newest ACTIVE_VERIFIED one, of a marker bundle
    /// still in force (not SUPERSEDED) - so an older version left behind by a stopped one never counts as current.
    /// </summary>
    internal static bool IsCurrent(Guid deploymentId, bool scopeHasActiveRow, Guid? activeRowDeploymentId, Guid? newestVerifiedDeploymentId, bool isLiveMarker) =>
        scopeHasActiveRow ? activeRowDeploymentId == deploymentId : isLiveMarker && newestVerifiedDeploymentId == deploymentId;

    /// <summary>The first engine reason code that has plain words (the order the engine gives them), else a general cause.</summary>
    internal static (string Cause, string Then) PlainCause(string? rawReason)
    {
        foreach (Match m in ReasonCode.Matches(rawReason ?? ""))
            if (PlainCauses.TryGetValue(m.Groups[1].Value, out var plain)) return plain;
        return (CouldNotApply, DeployCorrected);
    }

    /// <summary>The deployment's error on screen: when it stopped (the first refusal) and why, in one sentence, then what to do.</summary>
    internal static string StopReason(IReadOnlyList<WorkerAckView> stopped, bool afterVerification)
    {
        var ordered = stopped.OrderBy(a => a.ReceivedAt).ToList();
        var (cause, then) = ordered.Select(a => PlainCause(a.Reason)).FirstOrDefault(p => p.Cause != CouldNotApply, (Cause: CouldNotApply, Then: DeployCorrected));
        var at = ordered[0].ReceivedAt.UtcDateTime.ToString("d MMM HH:mm", CultureInfo.InvariantCulture) + " UTC";
        return (afterVerification ? $"Stopped after the engines restarted on {at}: " : $"Stopped on {at}, before it was confirmed: ") + cause + ". " + then;
    }

    /// <summary>Every refusal as the engines gave it, for the audit.</summary>
    internal static string RawReasons(IReadOnlyList<WorkerAckView> stopped) => string.Join("; ", stopped.Select(a =>
        $"{a.JobName} #{a.SubtaskIndex} {a.Phase} NACK at {a.ReceivedAt.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ} ({a.TopologyGeneration}): {a.Reason}"));

    /// <summary>
    /// C2's rule: the APPLY was sent (an APPLY row exists), no engine refuses it, every required member's answers (each subtask's
    /// newest) are an APPLY ACK for the content hash, and no deployment of the same scope was created after it.
    /// </summary>
    internal static bool CanReapply(IReadOnlyList<WorkerAckView> acks, IReadOnlyCollection<string> required, string contentHash, bool laterDeploymentExists)
    {
        if (laterDeploymentExists || required.Count == 0 || !acks.Any(a => a.Phase == "APPLY")) return false;
        var answers = Answers(acks);
        if (answers.Any(a => a.Status == "NACK")) return false;
        return required.All(job =>
        {
            var mine = answers.Where(a => a.JobName == job).ToList();
            return mine.Count > 0 && mine.All(a => a.Phase == "APPLY" && a.Status == "ACK" && a.BundleHash == contentHash);
        });
    }

    /// <summary>
    /// C1: when an engine's newest answer is a NACK, the deployment fails with a plain reason and its config_active row goes - for
    /// ACTIVE_VERIFIED only when it is the scope's current version (a superseded or rolled-back one changes nothing); for PROBING
    /// always (case 12). True when it stopped.
    /// </summary>
    private async Task<bool> StopIfRefusedAsync(NpgsqlConnection conn, DeploymentView d, BundleView b, bool afterVerification, CancellationToken ct)
    {
        var stopped = Stopped(d.Acks);
        if (stopped.Count == 0) return false;
        if (afterVerification && !await IsCurrentForAnswersAsync(conn, d, b)) return false;
        // the row's DELETE and the deployment's state go in one statement batch (committed together), then the bundle state and the audit
        await FailAsync(conn, d, b, StopReason(stopped, afterVerification), ct, RawReasons(stopped), dropActiveRow: true);
        return true;
    }

    /// <summary>Fix rounds 1-2: another deployment of the scope, of ANOTHER bundle (N2: a redeploy of the same content is no reason),
    /// already ACTIVE_VERIFIED and effective after d - by (effective time, creation), the engine's "newest effective governs". The
    /// stand-down and C2's condition 4 share it (N1), so a stood-down version never flips back.</summary>
    private const string NewerConfirmed =
        "(dep.state = 'ACTIVE_VERIFIED' AND dep.bundle_id <> @bundleId AND (COALESCE(dep.scheduled_for, dep.created_at), dep.created_at) > (@effective, @createdAt))";

    /// <summary>The asked millisecond, or the first free one after it when another deployment of the scope holds it.</summary>
    internal static long FirstFreeMillisecond(long askedMs, IReadOnlySet<long> taken)
    {
        var ms = askedMs;
        while (taken.Contains(ms)) ms++;
        return ms;
    }

    /// <summary>
    /// Fix round 3 (Flink review I1), the one place a deployment's effective time is fixed (CreateAsync): no two deployments of one
    /// scope share an effective time to the millisecond. The engines break such a tie by deployment id and the screen by creation
    /// order, so they could disagree; a time already held moves to the first free millisecond after it (invisible on screen), so the
    /// later-created is always the later-effective. Every state counts: a failed, partial or rolled-back deployment's APPLY stays on
    /// the topic and in the engines' list (F4 keeps a refused version's slot at its time). An immediate deploy keeps its own time.
    /// </summary>
    private async Task<DateTimeOffset> DistinctEffectiveAsync(BundleView b, DateTimeOffset requested, CancellationToken ct)
    {
        var askedMs = requested.ToUnixTimeMilliseconds();
        var from = DateTimeOffset.FromUnixTimeMilliseconds(askedMs);
        await using var conn = await _db.OpenConnectionAsync(ct);
        var taken = (await conn.QueryAsync<DateTime>("""
            SELECT COALESCE(dep.scheduled_for, dep.created_at) FROM cpm.config_deployment dep JOIN cpm.gate_config_bundle g ON g.bundle_id = dep.bundle_id
             WHERE g.site = @site AND g.scope_kind = @kind AND COALESCE(g.scope_ref, '') = @ref
               AND COALESCE(dep.scheduled_for, dep.created_at) >= @from AND COALESCE(dep.scheduled_for, dep.created_at) < @to
            """, new { site = b.Site, kind = b.ScopeKind, @ref = b.ScopeRef ?? "", from = from.UtcDateTime, to = from.AddMinutes(1).UtcDateTime }))
            .Select(t => new DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Utc)).ToUnixTimeMilliseconds()).ToHashSet();
        var ms = FirstFreeMillisecond(askedMs, taken);
        return ms == askedMs ? requested : DateTimeOffset.FromUnixTimeMilliseconds(ms);
    }

    /// <summary>Whether another deployment of d's scope meets <paramref name="condition"/> (SQL over <c>dep</c>).</summary>
    private static Task<bool> ScopeHasAsync(NpgsqlConnection conn, DeploymentView d, BundleView b, string condition) => conn.ExecuteScalarAsync<bool>("""
        SELECT EXISTS (SELECT 1 FROM cpm.config_deployment dep JOIN cpm.gate_config_bundle g ON g.bundle_id = dep.bundle_id
                        WHERE g.site = @site AND g.scope_kind = @kind AND COALESCE(g.scope_ref, '') = @ref AND dep.deployment_id <> @id AND
        """ + condition + ")", new { site = b.Site, kind = b.ScopeKind, @ref = b.ScopeRef ?? "", id = d.DeploymentId, bundleId = b.BundleId,
            effective = (d.ScheduledFor ?? d.CreatedAt).UtcDateTime, createdAt = d.CreatedAt.UtcDateTime });

    /// <summary>
    /// Fix round 1 (review concern 3): a PROBING deployment stands down when <see cref="NewerConfirmed"/> holds - the engine runs the
    /// newest effective version, so this one would never govern (a C2 comeback, or two deployments of one scope in flight). C2's
    /// condition 4 then keeps it down. True when it stood down.
    /// </summary>
    private async Task<bool> StandDownIfNewerConfirmedAsync(NpgsqlConnection conn, DeploymentView d, BundleView b, CancellationToken ct)
    {
        var newer = await ScopeHasAsync(conn, d, b, NewerConfirmed);
        if (newer) await FailAsync(conn, d, b, ReplacedFirst, ct);
        return newer;
    }

    private async Task<bool> IsCurrentForAnswersAsync(NpgsqlConnection conn, DeploymentView d, BundleView b)
    {
        var r = await conn.QueryFirstAsync("""
            SELECT EXISTS (SELECT 1 FROM cpm.config_active WHERE site = @site AND scope_kind = @kind AND scope_ref = @ref) AS has_row,
                   (SELECT deployment_id FROM cpm.config_active WHERE site = @site AND scope_kind = @kind AND scope_ref = @ref) AS row_deployment,
                   (SELECT dep.deployment_id FROM cpm.config_deployment dep JOIN cpm.gate_config_bundle g ON g.bundle_id = dep.bundle_id
                     WHERE g.site = @site AND g.scope_kind = @kind AND COALESCE(g.scope_ref, '') = @ref AND dep.state = 'ACTIVE_VERIFIED'
                     ORDER BY dep.created_at DESC LIMIT 1) AS newest_verified,
                   (SELECT state FROM cpm.gate_config_bundle WHERE bundle_id = @bundleId) AS bundle_state
            """, new { site = b.Site, kind = b.ScopeKind, @ref = b.ScopeRef ?? "", bundleId = b.BundleId });
        var liveMarker = b.Inherits && b.ScopeKind == "LOOP" && (string?)r.bundle_state == "ACTIVE_VERIFIED";
        return IsCurrent(d.DeploymentId, (bool)r.has_row, (Guid?)r.row_deployment, (Guid?)r.newest_verified, liveMarker);
    }

    /// <summary>C2: every engine applies a stopped or partial version again → PROBING; the PROBING case then verifies it (ProbeAsync).</summary>
    private async Task ReapplyIfEveryEngineAppliedAsync(NpgsqlConnection conn, DeploymentView d, BundleView b, IReadOnlyCollection<string> required, CancellationToken ct)
    {
        if (!CanReapply(d.Acks, required, d.ContentHash, laterDeploymentExists: false)) return;   // the in-memory checks first
        // condition 4: created after it (any state), or (fix round 2, N1) newer by the stand-down's own rule
        if (await ScopeHasAsync(conn, d, b, "(dep.created_at > @createdAt OR " + NewerConfirmed + ")")) return;
        var moved = await conn.ExecuteAsync("UPDATE cpm.config_deployment SET state = 'PROBING', error = NULL, updated_at = now() WHERE deployment_id = @id AND state = @state",
            new { id = d.DeploymentId, state = d.State });
        if (moved > 0)
            _logger.LogInformation("Configuration deployment {Deployment} ({State}) is applied by every engine again: probing it ({Error})", d.DeploymentId, d.State, d.Error);
    }
}
