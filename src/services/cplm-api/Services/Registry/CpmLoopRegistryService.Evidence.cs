// Extraction Phase 3 COPY of AMS.Api Services/CpmLoopRegistryService.cs — mechanical transforms only
// (namespace, literal v1 routes, no Asp.Versioning). The AMS.Api original keeps
// serving until Phase 6 deletes it; behavior changes are forbidden in either copy.
using System.Text.Json;
using Confluent.Kafka;
using Dapper;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Traverse.CplmApi.Services.Instruments;
using Traverse.CplmApi.Services.Registry;
using Traverse.CplmApi.Services.Structures;

namespace Traverse.CplmApi.Services;

/// <summary>Evidence publishing: the cplm.loop.evidence / cplm.loop.engineering broadcast to the Flink control plane (split from CpmLoopRegistryService, v2.5 2G.1; no behaviour change).</summary>
public sealed partial class CpmLoopRegistryService
{
    // ── Evidence publishing (the G13 path) ──────────────────────────────────

    public async Task<CpmBulkRepublishResult> BulkRepublishEvidenceAsync(IReadOnlyList<string> loopIds, CancellationToken ct)
    {
        await EnsureSchemaAsync(ct);
        // One existence query for the whole set (was a 3-query GetAsync per loop).
        HashSet<string> registered;
        await using (var conn = await _dataSource.OpenConnectionAsync(ct))
        {
            registered = (await conn.QueryAsync<string>(
                "SELECT loop_id FROM cpm.loop_registry WHERE loop_id = ANY(@ids)",
                new { ids = loopIds.Distinct(StringComparer.Ordinal).ToArray() })).ToHashSet(StringComparer.Ordinal);
        }
        var steps = new BulkRepublish.Steps(
            Exists: id => Task.FromResult(registered.Contains(id)),
            ProjectLinks: id => ProjectLinksAsync(id, ct),
            ProjectSignalAssets: ids => ProjectSignalAssetsBatchAsync(ids, ct),
            PublishEvidence: ids => PublishEvidenceBatchAsync(ids, ct));
        return await BulkRepublish.RunAsync(loopIds, steps, ct);
    }

    /// <summary>
    /// Batch form of <see cref="PublishEvidenceAsync"/>. The per-loop version
    /// costs a connection, three round trips and an awaited Kafka delivery each;
    /// this reads the whole set in two queries, mirrors peer status in two
    /// UPDATEs, and pipelines the produces behind a single flush.
    /// </summary>
    /// <summary>A loop's peers (the evidence envelope's, and the recalculation's loop batches, CHG-239 6.2g): every outgoing link
    /// of any rel_type, plus incoming PEER links. One definition, shared.</summary>
    public const string PeerLinksSql = """
        SELECT from_loop_id, to_loop_id FROM cpm.loop_link WHERE from_loop_id = ANY(@ids)
        UNION
        SELECT to_loop_id, from_loop_id FROM cpm.loop_link WHERE to_loop_id = ANY(@ids) AND rel_type = 'PEER'
        """;

    public async Task PublishEvidenceBatchAsync(IReadOnlyList<string> loopIds, CancellationToken ct)
    {
        if (loopIds.Count == 0) return;
        await EnsureSchemaAsync(ct);   // loop types Phase 1: normal_mode and the structure tables (cheap after the first call)
        var ids = loopIds.ToArray();
        await using var conn = await _dataSource.OpenConnectionAsync(ct);

        var peers = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (loop, peer) in await conn.QueryAsync<(string Loop, string Peer)>(PeerLinksSql, new { ids }))
        {
            if (!peers.TryGetValue(loop, out var list)) peers[loop] = list = new List<string>();
            list.Add(peer);
        }
        // Loop types Phase 1 (design section 3): the typed links (repair B2) and the active confirmed structures, one
        // set-based query each for the whole batch.
        var typedLinks = await StructureEnvelope.ReadLinksAsync(conn, ids);
        var memberships = await StructureEnvelope.ReadMembershipsAsync(conn, ids);

        var rows = (await conn.QueryAsync<(string LoopId, string? Monitoring, string? Engineering, string? CommandPath, string? NormalMode,
            string? RequiredDuty, string? LoopClass)>("""
            SELECT loop_id, monitoring::text, engineering::text, command_path, normal_mode, required_duty::text, loop_class::text
            FROM cpm.loop_registry WHERE loop_id = ANY(@ids)
            """, new { ids })).ToList();
        // v2.5 (2G.1): the loop model dimensions ride the same envelope as cplm.loop.model
        var models = (await conn.QueryAsync(CpmLoopRegistryReads.RegistrySelect + " WHERE loop_id = ANY(@ids)", new { ids }))
            .ToDictionary(r => (string)r.loop_id, r => CpmLoopRegistryReads.ReadModel(r), StringComparer.Ordinal);

        // Keep the registry's own mirror of peer status truthful for readiness
        // reads — two set-based UPDATEs instead of one per loop.
        var withPeers = rows.Where(r => peers.ContainsKey(r.LoopId)).Select(r => r.LoopId).ToArray();
        var withoutPeers = rows.Where(r => !peers.ContainsKey(r.LoopId)).Select(r => r.LoopId).ToArray();
        const string mirrorSql = """
            UPDATE cpm.loop_registry
            SET monitoring = jsonb_set(monitoring, '{evidence,peerLinksConfigured}', @configured::jsonb, true),
                updated_at = NOW()
            WHERE loop_id = ANY(@ids)
            """;
        if (withPeers.Length > 0)
            await conn.ExecuteAsync(mirrorSql, new { ids = withPeers, configured = "true" });
        if (withoutPeers.Length > 0)
            await conn.ExecuteAsync(mirrorSql, new { ids = withoutPeers, configured = "false" });

        var published = 0;
        foreach (var (loopId, monitoringJson, engineeringJson, commandPath, normalMode, requiredDuty, loopClass) in rows)
        {
            var monitoring = ParseJson(monitoringJson);
            var stepTest = monitoring.TryGetProperty("evidence", out var ev)
                && ev.TryGetProperty("stepTestApproved", out var st) && st.ValueKind == JsonValueKind.True;
            var envelope = EvidenceEnvelope(loopId,
                peers.TryGetValue(loopId, out var l) ? l : new List<string>(),
                typedLinks.TryGetValue(loopId, out var tl) ? tl : new List<StructureEnvelope.LinkEntry>(),
                stepTest, EngineeringParameter(engineeringJson, commandPath),
                models.TryGetValue(loopId, out var modelDto) ? ModelParameter(modelDto) : null,
                StructureEnvelope.StructureParameter(normalMode, memberships.GetValueOrDefault(loopId), requiredDuty, loopClass));   // CHG-420, CHG-415

            try
            {
                // Produce (not ProduceAsync): queue every message, then wait once
                // at the flush below instead of a round trip per loop.
                _producer.Produce(_options.MetadataTopic,
                    new Message<string, string> { Key = loopId, Value = envelope },
                    report =>
                    {
                        if (report.Error.IsError)
                            _logger.LogWarning("Loop evidence publish failed for {LoopId}: {Reason}",
                                loopId, report.Error.Reason);
                    });
                published++;
            }
            catch (Exception ex)
            {
                // Never fail onboarding on a broadcast hiccup: the topic is
                // compacted and a later publish recovers.
                _logger.LogWarning(ex, "Could not queue loop evidence for {LoopId}", loopId);
            }
        }

        try { _producer.Flush(TimeSpan.FromSeconds(30)); }
        catch (Exception ex) { _logger.LogWarning(ex, "Evidence flush did not complete"); }
        _logger.LogInformation("Published loop evidence for {Count} loop(s)", published);

        // CHG-305 (loop types H2): the instrument binding attribute rides every evidence publish (registry edits, structure
        // changes, retire / delete, bulk republish), so a structure change reaches the members' partner dependencies too.
        // Never fails the publish (logged).
        await _bindings.TryPublishAsync(rows.Select(r => r.LoopId).ToList(), withPartners: false, _logger, ct);
    }

    /// <summary>
    /// The per-loop metadata envelope, one definition for the single and the batch publish. Shape consumed by
    /// CplmParameterSetBroadcastSupport.applyUpdateToState: parameters[].name lands in broadcast state under
    /// "&lt;calcInstanceId&gt;:&lt;name&gt;". Order: evidence, engineering, model (when known), structure (always, loop types Phase 1).
    /// </summary>
    internal static string EvidenceEnvelope(string loopId, IReadOnlyList<string> peers, IReadOnlyList<StructureEnvelope.LinkEntry> links,
        bool stepTest, Dictionary<string, string> engineering, Dictionary<string, string>? model, Dictionary<string, string> structure)
    {
        var parameters = new List<Dictionary<string, string>>
        {
            new() { ["name"] = "cplm.loop.evidence", ["value"] = StructureEnvelope.EvidenceJson(peers, links, stepTest) },
            // P3-8 - the OP and PV engineering ranges (merge-only, applied after profile resolution); CHG-088: also vpApplicability.
            engineering,
        };
        if (model is not null) parameters.Add(model);
        parameters.Add(structure);
        return JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["calcInstanceId"] = loopId,
            ["parameters"] = parameters
        });
    }

    /// <summary>
    /// One loop. Loop types Phase 1: the batch path with one id, so both publish the same envelope (the topic is
    /// compacted by loop: a single republish without the structure attribute would erase it). The loop must be
    /// registered (both callers check); an unregistered id publishes nothing.
    /// </summary>
    public Task PublishEvidenceAsync(string loopId, CancellationToken ct) => PublishEvidenceBatchAsync(new[] { loopId }, ct);

    /// <summary>v2.5 (2G.1): the cplm.loop.model attribute - the five dimensions, the acquisition contract and the classification source.</summary>
    private static Dictionary<string, string> ModelParameter(CpmLoopModelDto m) => new()
    {
        ["name"] = "cplm.loop.model",
        ["value"] = LoopModelDimensions.BroadcastJson(new LoopModelDimensions.Resolved(m.ServiceFamily, m.DynamicClass, m.ObjectiveType, m.Topology, m.CommandPath, m.Acquisition, m.ClassificationSource)),
    };

    /// <summary>Retirement broadcast for one loop. Retained verbatim from the
    /// single-delete path so the broadcast consumer's contract does not move.</summary>
    private static string TombstoneEnvelope(string loopId) =>
        JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["__tombstone"] = true,
            ["key"] = loopId
        });
}
