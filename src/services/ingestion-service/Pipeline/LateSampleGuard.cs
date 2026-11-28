using Traverse.IngestionService.Backfill;
using Traverse.IngestionService.Models;

namespace Traverse.IngestionService.Pipeline;

/// <summary>The live subscriber a late message came from: its data source and the joiner settings to replay it with.</summary>
public sealed record LateSource(Guid DataSourceId, string Name, LoopIngestSettings Settings);

/// <summary>Where the live door sends a late message (CHG-228 Task 1.7); implemented by <see cref="LateSampleRouter"/>.</summary>
public interface ILateSampleRouter
{
    /// <summary>Backfill:MaxAgeDays: a late message older than this is dead-lettered (TOO_OLD), never offered.</summary>
    int MaxAgeDays { get; }

    /// <summary>Buffers one late sample of a loop. Never blocks on Kafka, IoTDB or Postgres.</summary>
    void Offer(RegistryLoop loop, string sourceFcs, OtParameterPoint point, LateSource source);
}

public enum LateVerdict { Live, Routed, TooOld }

/// <summary>The outcome label of ingestion_late_samples_total.</summary>
public static class LateOutcomes
{
    public const string Routed = "routed";
    public const string TooOld = "too_old";
    public const string BufferFull = "buffer_full";
    /// <summary>Every outcome label (Task 6.1e: /health lists them all).</summary>
    public static readonly string[] All = { Routed, TooOld, BufferFull };
}

/// <summary>
/// CHG-228 Task 1.7 (owner decision 11): the live door. A message older than the value the live <see cref="LoopJoiner"/>
/// holds for the SAME signal by more than past_skew_max_seconds (gateway store-and-forward replaying old values) would
/// overwrite that newer value; it is routed to the backfill path instead, or dead-lettered when it is older than
/// Backfill:MaxAgeDays. Either way it never reaches the live joiner. Per signal (controller ruling): a slow SP or MODE
/// unchanged for hours is never late when a newer value of it arrives, however fresh the other signals are. An MQTT
/// retained message (the broker replaying a topic's last value on subscribe) never takes the late path.
/// </summary>
public static class LateSampleGuard
{
    private const long DayMs = 86_400_000;

    /// <summary>Late = older than the signal's newest held value by MORE than the limit. A signal the loop has never
    /// held is never late, and a limit of 0 turns the check off.</summary>
    public static bool IsLate(long? newestOfSignalTsMs, long sampleTsMs, int pastSkewMaxSeconds) =>
        pastSkewMaxSeconds > 0 && newestOfSignalTsMs is { } newest && newest - sampleTsMs > pastSkewMaxSeconds * 1000L;

    public static bool IsTooOld(long sampleTsMs, long nowMs, int maxAgeDays) => sampleTsMs < nowMs - maxAgeDays * DayMs;

    /// <summary>Decides one mapped message. <see cref="LateVerdict.Live"/>: the caller accepts it into the joiner.
    /// <see cref="LateVerdict.Routed"/>: it was offered to the router. <see cref="LateVerdict.TooOld"/>: the caller
    /// dead-letters it. A retained message, or any message without a router, goes live exactly as before.</summary>
    public static LateVerdict Admit(LoopJoiner joiner, ILateSampleRouter? router, RegistryLoop loop, string sourceFcs,
        string parameter, MappedParameter mapped, OtLoopPayload payload, bool retained, LateSource source, long nowMs)
    {
        if (retained || router is null
            || !IsLate(joiner.NewestMemberTsMs(loop.LoopId, mapped.Role), payload.TsMs, source.Settings.PastSkewMaxSeconds))
            return LateVerdict.Live;
        if (IsTooOld(payload.TsMs, nowMs, router.MaxAgeDays))
        {
            IngestionMetrics.LateSample(LateOutcomes.TooOld);
            return LateVerdict.TooOld;
        }
        // The raw text is needed only to resolve MODE; numeric roles replay from the number (less buffer memory).
        router.Offer(loop, sourceFcs, new OtParameterPoint(parameter, payload.TsMs, payload.NumericValue,
            mapped.Role == "mode" ? payload.RawValue : null, payload.Quality), source);
        return LateVerdict.Routed;
    }
}
