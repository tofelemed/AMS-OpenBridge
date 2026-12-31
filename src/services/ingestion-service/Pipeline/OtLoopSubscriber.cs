using System.Text;
using System.Threading.Channels;
using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Extensions.ManagedClient;
using MQTTnet.Protocol;
using Traverse.IngestionService.Models;
using Traverse.IngestionService.Services;

namespace Traverse.IngestionService.Pipeline;

/// <summary>
/// One MQTT_LOOP_SAMPLES pipeline: managed MQTT client (stable client id, QoS 1,
/// auto-reconnect) → bounded channel → one consumer: resolve/parse/validate/map
/// → per-loop joiner → 5 s grid → <see cref="SampleOutbox"/> → Kafka tuples keyed by loop_id.
/// Nothing is silently dropped: a message of an unregistered loop is counted in the
/// parking inventory, a bad message of a registered loop goes to the OT DLQ.
///
/// CHG-454: the consumer never waits for Kafka or the database, and neither does the
/// grid. One consumer is enough then: the load rig measured more than 6,000 messages/s
/// over one MQTT connection. A full channel still slows MQTT consumption, so messages
/// queue at the broker while the session lasts.
/// </summary>
public sealed partial class OtLoopSubscriber : IAsyncDisposable
{
    private readonly DataSourceRow _row;
    private readonly string _password;
    private readonly LoopIngestSettings _settings;
    private readonly IReadOnlyList<string> _topics;
    private readonly MqttQualityOfServiceLevel _qos;
    private readonly CplmRegistryClient _registryClient;
    private readonly UnknownSourceInventory _inventory;
    private readonly UnknownSourceRepository _unknownRepo;
    private readonly DataSourceRepository _configRepo;
    private readonly SubscriberStatus _status;
    private readonly ILogger _logger;

    private readonly LoopRegistryCache _registry;
    private readonly LoopJoiner _joiner = new();
    internal LoopJoiner Joiner => _joiner;   // tests
    private readonly ILateSampleRouter? _late;   // CHG-228 Task 1.7
    private readonly LateSource _lateSource;
    private readonly Backfill.Gaps.GapDetector? _gaps;   // CHG-236 Task 5.1: null when Gaps:Enabled is false
    internal Backfill.Gaps.GapDetector? Gaps => _gaps;   // tests
    private readonly IngestionOptions _options;
    private readonly Channel<(string Topic, byte[] Payload, bool Retained)> _channel;
    private readonly DeadLetterWriter _deadLetters;
    private readonly SampleOutbox _outbox;
    internal SampleOutbox Outbox => _outbox;   // tests
    private readonly FeedHealth _feed;
    internal FeedHealth Feed => _feed;   // tests
    private readonly RateLimitedLogger _log;
    private readonly CancellationTokenSource _cts = new();
    private readonly CancellationTokenSource _sendCts = new();   // outlives _cts: made samples are still sent at a stop
    private readonly List<Task> _workers = new();
    private IManagedMqttClient? _client;
    private readonly ILoopStateStore? _stateRepo;
    private long _receivedSinceTouch;

    private string Name => _status.Name;

    /// <summary>CHG-454: messages the broker may have on their way to us. With Mosquitto's own 20 the feed is limited to 20
    /// per acknowledgement round trip; with 1,171 loops the values were 1 to 2 s older then.</summary>
    private const ushort ReceiveWindow = 1000;

    public OtLoopSubscriber(DataSourceRow row, string password, LoopIngestSettings settings,
        IReadOnlyList<string> topics, int qos, CplmRegistryClient registryClient,
        ILoopSampleSink sink, UnknownSourceInventory inventory, UnknownSourceRepository unknownRepo,
        DataSourceRepository configRepo, SubscriberStatus status, ILogger logger,
        LoopRegistryCache? registry = null, ILoopStateStore? stateRepo = null, ILateSampleRouter? lateRouter = null,
        Backfill.Gaps.GapDetectorFactory? gaps = null, IngestionOptions? options = null)
    {
        _options = options ?? new IngestionOptions();
        _channel = Channel.CreateBounded<(string, byte[], bool)>(
            new BoundedChannelOptions(_options.QueueCapacity) { FullMode = BoundedChannelFullMode.Wait });
        _deadLetters = new DeadLetterWriter(sink, status, _options.DeadLetterCapacity, logger);
        _outbox = new SampleOutbox(sink, status, _options.OutboxCapacity, logger,
            onHole: (from, to) => _gaps?.RecordLost(from, to));
        _feed = new FeedHealth(_options, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        _log = new RateLimitedLogger(logger);
        _stateRepo = stateRepo;
        _late = lateRouter;
        _lateSource = new LateSource(row.ConfigId, status.Name, settings);
        _row = row; _password = password; _settings = settings; _topics = topics;
        _qos = (MqttQualityOfServiceLevel)Math.Clamp(qos, 0, 2);
        _registryClient = registryClient; _inventory = inventory;
        _unknownRepo = unknownRepo; _configRepo = configRepo; _status = status; _logger = logger;
        _registry = registry ?? new LoopRegistryCache(); // tests pre-seed; a failed refresh keeps the seed
        _gaps = gaps?.Create(row.ConfigId, status.Name, _registry);
    }

    public async Task StartAsync(CancellationToken hostCt)
    {
        var ct = _cts.Token;

        // First registry pull before subscribing — a failure still starts the subscriber
        // (everything parks, visibly) and the refresh loop keeps retrying.
        await RefreshRegistryAsync(hostCt, runStartup: false);

        var mqtt = ProfileConfig.FromJson(_row.ProfileConfig).Mqtt;
        var clientId = DataSourceDto.DeriveClientId(_row.ConfigId, mqtt);
        var timeout = TimeSpan.FromSeconds(_row.TimeoutSeconds > 0 ? _row.TimeoutSeconds : 30);
        if (!MqttClientOptionsFactory.TryBuild(_row, _password, clientId,
                cleanSession: mqtt?.CleanSession ?? false,
                sessionExpirySeconds: (uint)Math.Max(0, mqtt?.SessionExpirySeconds ?? 86400),
                timeout, out var options, out var error, ReceiveWindow))
        {
            _status.ConnectionError = error;
            _logger.LogError("[{Name}] cannot build MQTT options: {Error}", Name, error);
            return;
        }

        _client = new MqttFactory().CreateManagedMqttClient();
        _client.ConnectedAsync += _ =>
        {
            _status.Connected = true;
            _status.ConnectionError = null;
            _logger.LogInformation("[{Name}] connected to {Url} as {ClientId}", Name, _row.ConnectionUrl, clientId);
            return Task.CompletedTask;
        };
        _client.DisconnectedAsync += e =>
        {
            if (_status.Connected) IngestionMetrics.MqttReconnect(Name);
            _status.Connected = false;
            _status.ConnectionError = e.Exception?.Message ?? e.ReasonString ?? e.Reason.ToString();
            _log.Log("mqtt-disconnect", LogLevel.Warning,
                "[{Name}] MQTT disconnected: {Reason} — managed client will reconnect", Name, _status.ConnectionError);
            return Task.CompletedTask;
        };
        _client.ConnectingFailedAsync += e =>
        {
            _status.Connected = false;
            _status.ConnectionError = e.Exception?.Message ?? "connect failed";
            _log.Log("mqtt-connect-fail", LogLevel.Warning,
                "[{Name}] MQTT connect failed: {Reason} — retrying", Name, _status.ConnectionError);
            return Task.CompletedTask;
        };
        _client.ApplicationMessageReceivedAsync += async e =>
        {
            var payload = e.ApplicationMessage.PayloadSegment.Count > 0
                ? e.ApplicationMessage.PayloadSegment.ToArray()
                : Array.Empty<byte>();
            await _channel.Writer.WriteAsync((e.ApplicationMessage.Topic, payload, e.ApplicationMessage.Retain), ct);
        };

        await _client.StartAsync(new ManagedMqttClientOptionsBuilder()
            .WithClientOptions(options!)
            .WithAutoReconnectDelay(TimeSpan.FromSeconds(5))
            .Build());
        await _client.SubscribeAsync(_topics.Select(t =>
            new MqttTopicFilterBuilder().WithTopic(t).WithQualityOfServiceLevel(_qos).Build()).ToList());
        _logger.LogInformation("[{Name}] subscribed to {Topics} (qos {Qos}); registry has {Loops} loops",
            Name, string.Join(", ", _topics), (int)_qos, _registry.Count);

        await SeedFromStateStoreAsync(ct);
        await RunStartupAsync(ct);   // registry loaded: take over the open rows after the seed; otherwise the first load does it

        _workers.Add(Task.Run(() => ConsumeLoopAsync(ct), ct));
        _workers.Add(Task.Run(() => RegistryLoopAsync(ct), ct));
        StartTimers(ct);
    }

    // ── per-message pipeline ────────────────────────────────────────────────
    private async Task ConsumeLoopAsync(CancellationToken ct)
    {
        await foreach (var (topic, body, retained) in _channel.Reader.ReadAllAsync(ct))
        {
            try { await ProcessAsync(topic, body, retained, ct); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _log.Log("pipeline-error", LogLevel.Error,
                    "[{Name}] pipeline error on {Topic}: {Message}", Name, topic, ex.Message);
            }
        }
    }

    /// <param name="retained">MQTT retain flag: a broker replay of the topic's last value, never late (CHG-228).</param>
    internal async Task ProcessAsync(string topic, byte[] body, bool retained, CancellationToken ct)
    {
        IngestionMetrics.MessagesReceived(Name);
        Interlocked.Increment(ref _status.MessagesReceived);
        Interlocked.Increment(ref _receivedSinceTouch);
        _status.LastMessageAt = DateTimeOffset.UtcNow;
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (!retained) _feed.OnMessage(nowMs);   // a broker replay says nothing about the plant

        if (!OtTopicParser.TryParse(_settings.TopicTemplate, topic, out var id, out var terr))
        {
            DeadLetter(DlqReasons.TopicShapeMismatch, topic, body, terr, key: null);
            return;
        }

        // CHG-454: the registry first. Most of a plant's messages can belong to loops that are not registered; they are
        // counted and end here, before their payload is read.
        if (!_registry.TryResolve(id!.LoopTag, out var loop))
        {
            var sourceKey = $"{id.Site}|{id.Fcs}|{id.LoopTag}";
            Park(DlqReasons.LoopNotRegistered, sourceKey, topic, body);
            if (_options.Unregistered == UnregisteredPolicy.DeadLetter)
                DeadLetter(DlqReasons.LoopNotRegistered, topic, body, null, key: sourceKey);
            return;
        }

        if (!retained) _feed.OnLoopMessage(loop.LoopId, nowMs);

        var payload = OtPayloadParser.Parse(body, nowMs, _settings.FutureSkewMaxSeconds, out var reason, out var detail);
        if (payload is null)
        {
            DeadLetter(reason!, topic, body, detail, key: id.LoopTag);
            return;
        }

        if (!OtConsistencyValidator.Validate(id, payload, out reason, out detail))
        {
            DeadLetter(reason!, topic, body, detail, key: id.LoopTag);
            return;
        }

        // Warn-only checks: class naming and source units are advisory (assessment §5).
        if (!string.IsNullOrEmpty(id.ProcessClass) &&
            (Contradicts(id.ProcessClass, payload.Line) || Contradicts(id.ProcessClass, payload.ProcessUnit)))
            IngestionMetrics.ClassMismatchWarning(Name);

        // CHG-236 fix: the startup step (seed, take-over, source-wide check) has run before anything of this sample is accepted.
        if (!_startupDone) await RunStartupAsync(ct);

        if (!LoopParameterMapper.TryMap(id.Parameter, payload, _settings, out var mapped, out reason))
        {
            var sourceKey = $"{loop.LoopId}|{id.Parameter}";
            Park(reason!, sourceKey, topic, body);
            DeadLetter(reason!, topic, body, $"parameter '{id.Parameter}'", key: sourceKey);
            return;
        }

        // A MODE the engine cannot read is not an error anywhere — it is simply
        // counted not-auto, and G1 then excludes every window of the loop while G0
        // stays green. Say so here, or the whole fleet goes dark in silence.
        if (mapped!.Role == "mode" && !ModeVocabulary.IsRecognised(mapped.ModeString))
        {
            IngestionMetrics.ModeUnrecognised(Name);
            var mode = Short(mapped.ModeString) ?? "(null)";
            _log.Log($"mode-unrecognised-{mode}", LogLevel.Warning,
                "[{Name}] MODE '{Mode}' (loop {Loop}) is not in the engine's vocabulary — " +
                "it will count as NOT auto and G1 will exclude this loop. Add it to " +
                "profile_config.loop_ingest.mode_value_map (e.g. 1=AUT, 2=MAN, 3=CAS, 4=IMAN).",
                Name, mode, loop.LoopId);
        }

        IngestionMetrics.SourceLatency(nowMs - payload.TsMs);
        // CHG-228 Task 1.7 (owner decision 11): a late message never reaches the live joiner.
        var heldTs = _joiner.NewestMemberTsMs(loop.LoopId, mapped.Role);
        var door = LateSampleGuard.Admit(_joiner, _late, loop, id.Fcs, id.Parameter, mapped!, payload, retained, _lateSource, nowMs);
        if (door == LateVerdict.TooOld)
            DeadLetter(DlqReasons.TooOld, topic, body, $"older than {_late!.MaxAgeDays} days", key: loop.LoopId);
        if (door != LateVerdict.Live) return;
        // CHG-454: lag is measured on values that really changed. A retained replay or a repeat of an unchanged value
        // carries an old source time without being late.
        if (!retained && payload.TsMs > heldTs) _feed.OnAdvance(loop.LoopId, nowMs - payload.TsMs, nowMs);
        _joiner.Accept(loop, id.Fcs, mapped!, payload, _settings, nowMs);
        _gaps?.OnSample(loop.LoopId, payload.TsMs);   // CHG-236: accepted live samples only; memory only
    }

    /// <summary>Counts the message in the unknown-source list, which keeps the newest payload of each source.</summary>
    private void Park(string reason, string sourceKey, string topic, byte[] body)
    {
        _inventory.Record(_row.ConfigId, reason, sourceKey, topic, body);
        IngestionMetrics.MessagesParked(Name, reason);
        Interlocked.Increment(ref _status.Parked);
    }

    /// <summary>Hands the message to the dead-letter writer; never waits for Kafka (CHG-454).</summary>
    private void DeadLetter(string reason, string topic, byte[] body, string? detail, string? key)
    {
        IngestionMetrics.MessagesDeadLettered(Name, reason);
        Interlocked.Increment(ref _status.DeadLettered);
        detail = Short(detail);   // it can repeat a value of the message
        _log.Log($"dlq-{reason}", LogLevel.Warning,
            "[{Name}] {Reason} on {Topic}: {Detail}", Name, reason, topic, detail ?? "-");
        _deadLetters.Write(key ?? topic, new DeadLetterRecord(reason, _row.ConfigId, topic, RawJson(body),
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), detail));
    }

    // ── helpers ─────────────────────────────────────────────────────────────
    private static bool Contradicts(string topicValue, string? payloadValue) =>
        !string.IsNullOrEmpty(payloadValue) &&
        !string.Equals(topicValue, payloadValue, StringComparison.OrdinalIgnoreCase);

    /// <summary>A real message has a few hundred bytes. Thousands of dead letters can wait in memory, so a huge one is cut.</summary>
    private const int LetterBytes = 8 * 1024;

    private static string? Short(string? text) => text is { Length: > 500 } ? text[..500] + "..." : text;

    private static string RawJson(byte[] body)
    {
        var text = Encoding.UTF8.GetString(body, 0, Math.Min(body.Length, LetterBytes));
        if (body.Length > LetterBytes) return System.Text.Json.JsonSerializer.Serialize(new { raw = text, bytes = body.Length });
        // Readers of the dead-letter topic get JSON in the payload field, whatever arrived.
        return text.Length > 0 && (text[0] == '{' || text[0] == '[')
            ? text
            : System.Text.Json.JsonSerializer.Serialize(new { raw = text });
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _channel.Writer.TryComplete();
        if (_client is not null)
        {
            try { await _client.StopAsync(); } catch { /* shutting down */ }
            _client.Dispose();
        }
        try { await Task.WhenAll(_workers).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch { /* workers observed cancellation */ }
        // CHG-454: what is already made still goes to Kafka, for at most two seconds.
        await Task.WhenAll(_outbox.DrainAsync(TimeSpan.FromSeconds(2)), _deadLetters.DisposeAsync().AsTask());
        _sendCts.Cancel();
        try { await _inventory.FlushAsync(_unknownRepo, _logger, CancellationToken.None); }
        catch { /* final flush is best-effort */ }
        // Save last-known values on the way out: a planned restart should lose nothing,
        // and the periodic save may be up to a minute stale.
        try { await SaveStateAsync(CancellationToken.None); }
        catch { /* final save is best-effort */ }
        if (_gaps is not null) await _gaps.DisposeAsync();   // CHG-236: writes what is queued (never throws)
        _cts.Dispose();
        _sendCts.Dispose();
    }
}
