using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using AMS.Api.Services;
using AMS.Infrastructure.Kafka;

namespace AMS.Api.BackgroundServices;

/// <summary>
/// CHG-229 - historian writer for backfilled samples: same parse and IoTDB write path as
/// the live consumer, but reading Cplm:BackfillSamplesTopic with its own consumer group
/// (traverse-cpa-iotdb-raw-loop-backfill). IoTDB writes are idempotent by (device,
/// timestamp), so a replayed or overlapping backfill is safe.
/// </summary>
public sealed class BackfillRawLoopIotDbConsumer : RawLoopIotDbConsumer
{
    public const string BackfillGroupId = "traverse-cpa-iotdb-raw-loop-backfill";

    public BackfillRawLoopIotDbConsumer(
        ILogger<BackfillRawLoopIotDbConsumer> logger,
        IotDbWriteClient iotdb,
        IOptions<CplmOptions> cplmOptions,
        IOptions<KafkaOptions> kafka)
        : base(logger, iotdb, cplmOptions, kafka,
               new RawLoopConsumerSettings(cplmOptions.Value.BackfillSamplesTopic, BackfillGroupId))
    {
    }
}
