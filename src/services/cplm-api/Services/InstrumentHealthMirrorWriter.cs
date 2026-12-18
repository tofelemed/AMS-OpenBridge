// v2.5 Task 1H.5 (spec v6 §4.5, §4.8): the durable mirror of the Instrumental health plane.
// Gateway-validated observations land in cpm.instrument_health_observation / cpm.source_availability
// (insert-ignore on the ledger key, so redelivery is idempotent); Flink context records land in
// cpm.device_health_interval / cpm.loop_health_context (upsert by device+from+revision, so a CLOSE
// updates the row its OPEN created while a REVISION is a new row). Pure DB writer, no Kafka.
using System.Text.Json;
using Dapper;
using Npgsql;
using NpgsqlTypes;
using Traverse.CplmApi.Services.Instruments;

namespace Traverse.CplmApi.Services;

public sealed class InstrumentHealthMirrorWriter
{
    private readonly NpgsqlDataSource _db;

    private DateTime? _lastEffectPrune;   // CHG-304: the 90-day effect delete runs at most once an hour

    public InstrumentHealthMirrorWriter([FromKeyedServices("cplm")] NpgsqlDataSource db) => _db = db;

    private static string? S(JsonElement e, string n) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    private static long L(JsonElement e, string n) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out var v) ? v : 0;
    private static bool B(JsonElement e, string n) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.True;
    private static string[] Arr(JsonElement e, string n) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.Array
            ? p.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray() : Array.Empty<string>();
    private static DateTime? Ts(string? iso) =>
        DateTimeOffset.TryParse(iso, null, System.Globalization.DateTimeStyles.AssumeUniversal, out var t) ? t.UtcDateTime : null;
    private static DateTime? Ms(long ms) => ms > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime : null;
    private static DateTime? OptMs(JsonElement e, string n) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.Number ? Ms(p.GetInt64()) : null;

    // N-1: each Apply method reads EVERYTHING it needs from the record first (RecordRejectedException.Parse), then opens the
    // connection - a malformed record is rejected (skipped and counted) before any database call; a type error after the
    // connection opens is the database's or the code's, so it waits and retries.

    /// <summary>One record from traverse.cpa.instrument.health.v1 (gateway wrapper + observation). Returns false when not JSON.</summary>
    public async Task<bool> ApplyObservationAsync(string json, CancellationToken ct)
    {
        JsonElement root;
        try { root = JsonDocument.Parse(json).RootElement; } catch (JsonException) { return false; }
        var p = RecordRejectedException.Parse(() => ParseObservation(root, json));
        // CHG-307 (H2): a reseed record (POST /instruments/reseed-engine) only restores the engine's device state; CPA already
        // has that state, so it writes neither a ledger row nor a state change.
        if (IsSeed(root)) return true;
        // CHG-284 (H1.5): a PRM adapter record also moves the device's state (cpm.instrument_state), in the same transaction
        // as its ledger row, and only when that row is new - a redelivery changes nothing.
        var prm = p.Availability is null ? InstrumentStateSql.ParsePrm(root, ReceivedAt(root)) : null;
        if (prm is not null) await InstrumentSchema.EnsureAsync(_db, ct);
        await using var conn = await _db.OpenConnectionAsync(ct);
        if (p.Availability is { } a)
        {
            await conn.ExecuteAsync("""
                INSERT INTO cpm.source_availability (tenant_id, site, source_id, state, since_at, received_at, last_will)
                VALUES (@tenant, @site, @source, @state, @since, @received, @lastWill)
                ON CONFLICT (tenant_id, site, source_id, since_at) DO NOTHING
                """, a);
            return true;
        }
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO cpm.instrument_health_observation
                (observation_id, tenant_id, site, source_id, device_id, message_kind, producer_id, producer_epoch, sequence,
                 state_revision, state_complete, observed_at, verified_at, published_at, received_at, mqtt_retained,
                 authenticated_producer, gateway_flags, active_flags, collection_state, measurement_impact, payload)
            VALUES (@obs, @tenant, @site, @source, @device, @kind, @producer, @epoch, @seq, @rev, @complete, @observed, @verified,
                    @published, @received, @retained, @auth, @gwFlags, @flags, @collection, @impact, @payload)
            ON CONFLICT (tenant_id, site, source_id, observation_id) DO NOTHING
            """, conn);
        foreach (var (name, value) in p.Values!) cmd.Parameters.Add(value is NpgsqlParameter np ? np : new NpgsqlParameter(name, value));
        if (prm is null)
        {
            await cmd.ExecuteNonQueryAsync(ct);
            return true;
        }
        await using var tx = await conn.BeginTransactionAsync(ct);
        cmd.Transaction = tx;
        if (await cmd.ExecuteNonQueryAsync(ct) > 0) await InstrumentStateSql.ApplyPrmAsync(conn, tx, prm);
        await tx.CommitAsync(ct);
        return true;
    }

    /// <summary>CHG-307: the record's gateway flags contain SEED (sent by cplm-api's reseed, never by the PRM adapter).</summary>
    public static bool IsSeed(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("gateway", out var g)
        && Arr(g, "flags").Contains(EngineReseed.SeedFlag, StringComparer.Ordinal);

    private static DateTime ReceivedAt(JsonElement root) =>
        (root.TryGetProperty("gateway", out var g) ? Ts(S(g, "received_at")) : null) ?? DateTime.UtcNow;

    private sealed record ObservationParse(object? Availability, List<(string Name, object Value)>? Values);

    private static ObservationParse ParseObservation(JsonElement root, string json)
    {
        var gw = root.TryGetProperty("gateway", out var g) ? g : default;
        var o = root.TryGetProperty("observation", out var ob) ? ob : root;
        var kind = S(o, "message_kind");
        var tenant = S(o, "tenant_id") ?? ""; var site = S(o, "site_id") ?? ""; var source = S(o, "source_id") ?? "";
        var receivedAt = Ts(S(gw, "received_at")) ?? Ts(S(o, "published_at")) ?? DateTime.UtcNow;
        if (kind == "SOURCE_AVAILABILITY")
            return new(new { tenant, site, source, state = S(o, "state") ?? "UNKNOWN", since = Ts(S(o, "since")) ?? receivedAt,
                received = receivedAt, lastWill = B(o, "last_will") }, null);
        var state = o.ValueKind == JsonValueKind.Object && o.TryGetProperty("state", out var st) ? st : default;
        return new(null, new List<(string, object)>
        {
            ("obs", S(o, "observation_id") ?? ""), ("tenant", tenant), ("site", site), ("source", source),
            ("device", S(o, "device_id") ?? ""), ("kind", kind ?? ""), ("producer", S(o, "producer_id") ?? ""),
            ("epoch", L(o, "producer_epoch")), ("seq", L(o, "sequence")), ("rev", L(o, "state_revision")),
            ("complete", B(o, "state_complete")),
            ("observed", (object?)Ts(S(o, "observed_at")) ?? DBNull.Value), ("verified", (object?)Ts(S(o, "verified_at")) ?? DBNull.Value),
            ("published", (object?)Ts(S(o, "published_at")) ?? DBNull.Value), ("received", receivedAt),
            ("retained", B(gw, "mqtt_retained")), ("auth", (object?)S(gw, "authenticated_producer") ?? DBNull.Value),
            ("gwFlags", Arr(gw, "flags")), ("flags", Arr(state, "active_flags")),
            ("collection", S(state, "collection_state") ?? "UNKNOWN"), ("impact", S(state, "measurement_impact") ?? "UNKNOWN"),
            ("payload", new NpgsqlParameter("payload", NpgsqlDbType.Jsonb) { Value = json }),
        });
    }

    /// <summary>One record from traverse.cpa.context.instrument-health.v1 (DEVICE_INTERVAL, LOOP_CONTEXT or, CHG-304,
    /// HEALTH_EFFECT).</summary>
    public async Task<bool> ApplyContextAsync(string json, CancellationToken ct)
    {
        JsonElement root;
        try { root = JsonDocument.Parse(json).RootElement; } catch (JsonException) { return false; }
        var (kind, args) = RecordRejectedException.Parse(() => ParseContext(root));
        if (args is null) return false;
        if (kind != "DEVICE_INTERVAL") await InstrumentHealthSchema.EnsureAsync(_db, ct);   // CHG-304: the H2 columns / table
        if (args is HealthEffect effect)
        {
            await HealthEffectSql.UpsertAsync(_db, effect, json, ct);
            var now = DateTime.UtcNow;
            if (HealthEffectRecord.PruneDue(_lastEffectPrune, now))
            {
                await HealthEffectSql.PruneAsync(_db, now, ct);
                _lastEffectPrune = now;
            }
            return true;
        }
        await using var conn = await _db.OpenConnectionAsync(ct);
        if (kind == "DEVICE_INTERVAL")
        {
            await conn.ExecuteAsync("""
                INSERT INTO cpm.device_health_interval
                    (tenant_id, site, device_id, from_at, to_at, boundary_kind, active_flags, collection_state, measurement_impact,
                     health_state_id, affected_variable_ids, from_observation_id, revision)
                VALUES (@tenant, @site, @device, @from, @to, @boundary, @flags, @collection, @impact, @stateId, @affected, @obs, @rev)
                ON CONFLICT (tenant_id, site, device_id, from_at, revision) DO UPDATE SET
                    to_at = EXCLUDED.to_at, boundary_kind = EXCLUDED.boundary_kind, active_flags = EXCLUDED.active_flags,
                    collection_state = EXCLUDED.collection_state, measurement_impact = EXCLUDED.measurement_impact,
                    health_state_id = EXCLUDED.health_state_id, affected_variable_ids = EXCLUDED.affected_variable_ids,
                    recorded_at = now()
                """, args);
            return true;
        }
        await conn.ExecuteAsync("""
            INSERT INTO cpm.loop_health_context
                (loop_id, signal_role, device_id, binding_id, from_at, to_at, eligibility, descriptive_eligibility, reason,
                 health_state_id, active_flags, collection_state, measurement_impact, interval_revision, emitted_at,
                 health_mode, link_kind, partner_loop_id, no_comm)
            VALUES (@loop, @role, @device, @binding, @from, @to, @elig, @desc, @reason, @stateId, @flags, @collection, @impact, @rev, @emitted,
                    @healthMode, @linkKind, @partner, @noComm)
            ON CONFLICT (loop_id, signal_role, from_at, interval_revision) DO UPDATE SET
                device_id = EXCLUDED.device_id, binding_id = EXCLUDED.binding_id, to_at = EXCLUDED.to_at,
                eligibility = EXCLUDED.eligibility, descriptive_eligibility = EXCLUDED.descriptive_eligibility,
                reason = EXCLUDED.reason, health_state_id = EXCLUDED.health_state_id, active_flags = EXCLUDED.active_flags,
                collection_state = EXCLUDED.collection_state, measurement_impact = EXCLUDED.measurement_impact,
                emitted_at = EXCLUDED.emitted_at, health_mode = EXCLUDED.health_mode, link_kind = EXCLUDED.link_kind,
                partner_loop_id = EXCLUDED.partner_loop_id, no_comm = EXCLUDED.no_comm
            """, args);
        return true;
    }

    /// <summary>The statement's arguments for a context record (null: not a record kind this mirror stores).</summary>
    private static (string? Kind, object? Args) ParseContext(JsonElement root)
    {
        var kind = S(root, "record_kind");
        if (kind == "DEVICE_INTERVAL" && root.TryGetProperty("interval", out var i) && i.ValueKind == JsonValueKind.Object)
            return (kind, new
            {
                tenant = S(i, "tenant_id") ?? "", site = S(i, "site") ?? "", device = S(i, "device_id") ?? "",
                from = Ms(L(i, "from_ms")) ?? DateTime.UtcNow, to = OptMs(i, "to_ms"),
                boundary = S(i, "boundary_kind") ?? "OPEN", flags = Arr(i, "active_flags"),
                collection = S(i, "collection_state") ?? "UNKNOWN", impact = S(i, "measurement_impact") ?? "UNKNOWN",
                stateId = S(i, "health_state_id") ?? "", affected = Arr(i, "affected_variable_ids"),
                obs = S(i, "from_observation_id") ?? "", rev = (int)L(i, "revision"),
            });
        if (kind == HealthEffectRecord.Kind) return (kind, HealthEffectRecord.Parse(root, DateTime.UtcNow));
        if (kind != "LOOP_CONTEXT") return (kind, null);
        var hasInterval = root.TryGetProperty("interval", out var iv) && iv.ValueKind == JsonValueKind.Object;
        var emitted = Ms(L(root, "emitted_at_ms")) ?? DateTime.UtcNow;
        return (kind, new
        {
            loop = S(root, "loop_id") ?? "", role = S(root, "role") ?? "", device = S(root, "device_id") ?? "",
            binding = S(root, "binding_id") ?? "",
            from = hasInterval ? Ms(L(iv, "from_ms")) ?? emitted : emitted,
            to = hasInterval ? OptMs(iv, "to_ms") : null,
            elig = S(root, "eligibility") ?? "UNKNOWN", desc = S(root, "descriptive_eligibility") ?? "UNKNOWN",
            reason = S(root, "reason") ?? "", stateId = hasInterval ? S(iv, "health_state_id") ?? "" : "",
            flags = hasInterval ? Arr(iv, "active_flags") : Array.Empty<string>(),
            collection = hasInterval ? S(iv, "collection_state") ?? "UNKNOWN" : "UNKNOWN",
            impact = hasInterval ? S(iv, "measurement_impact") ?? "UNKNOWN" : "UNKNOWN",
            rev = hasInterval ? (int)L(iv, "revision") : 0, emitted,
            // CHG-304 (H2): optional; older records have none of them
            healthMode = S(root, "health_mode"), linkKind = S(root, "link_kind"), partner = S(root, "partner_loop_id"),
            noComm = B(root, "no_comm"),
        });
    }
}
