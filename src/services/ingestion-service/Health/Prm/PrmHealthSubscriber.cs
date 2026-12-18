using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Extensions.ManagedClient;
using MQTTnet.Protocol;
using Traverse.IngestionService.Models;
using Traverse.IngestionService.Pipeline;
using Traverse.IngestionService.Services;

namespace Traverse.IngestionService.Health.Prm;

/// <summary>
/// CHG-284 (loop types H1.5): the read-only subscriber for one MQTT_PRM data source - the PRM patrol results the
/// exporter publishes on prm/data/&lt;relay&gt;/device_diagnostics (the feed Instrumental reads, on the same broker). Per
/// message: translate (<see cref="PrmHealthTranslator"/>) → drop a repeated event_id → forward to the instrument-health
/// topic keyed by the tag. Refused messages go to the health DLQ with a reason, so a bad PRM row never stalls loop
/// ingestion. The MQTT plumbing is the Instrumental health subscriber's; credentials come from the data-source row.
/// </summary>
public sealed class PrmHealthSubscriber : IAsyncDisposable
{
    private readonly DataSourceRow _row;
    private readonly string _password;
    private readonly PrmHealthSettings _settings;
    private readonly IReadOnlyList<string> _topics;
    private readonly int _qos;
    private readonly IInstrumentalHealthSink _sink;
    private readonly SubscriberStatus _status;
    private readonly ILogger _logger;
    private readonly HealthDedupe _dedupe = new();
    private readonly Channel<(string Topic, byte[] Payload, bool Retained)> _channel =
        Channel.CreateBounded<(string, byte[], bool)>(new BoundedChannelOptions(10_000) { FullMode = BoundedChannelFullMode.Wait });
    private readonly CancellationTokenSource _cts = new();
    private readonly List<Task> _workers = new();
    private IManagedMqttClient? _client;

    public PrmHealthSubscriber(DataSourceRow row, string password, PrmHealthSettings settings, IReadOnlyList<string> topics, int qos,
        IInstrumentalHealthSink sink, SubscriberStatus status, ILogger logger)
    {
        _row = row; _password = password; _settings = settings; _topics = topics; _qos = qos;
        _sink = sink; _status = status; _logger = logger;
    }

    private string Name => _row.Name;

    public async Task StartAsync(CancellationToken hostCt)
    {
        var ct = _cts.Token;
        var mqtt = ProfileConfig.FromJson(_row.ProfileConfig).Mqtt;
        var clientId = DataSourceDto.DeriveClientId(_row.ConfigId, mqtt);
        var timeout = TimeSpan.FromSeconds(_row.TimeoutSeconds > 0 ? _row.TimeoutSeconds : 30);
        if (!MqttClientOptionsFactory.TryBuild(_row, _password, clientId,
                cleanSession: mqtt?.CleanSession ?? false,
                sessionExpirySeconds: (uint)Math.Max(0, mqtt?.SessionExpirySeconds ?? 86400),
                timeout, out var options, out var error))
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
            return Task.CompletedTask;
        };
        _client.ConnectingFailedAsync += e =>
        {
            _status.Connected = false;
            _status.ConnectionError = e.Exception?.Message ?? "connect failed";
            return Task.CompletedTask;
        };
        _client.ApplicationMessageReceivedAsync += async e =>
        {
            var payload = e.ApplicationMessage.PayloadSegment.Count > 0 ? e.ApplicationMessage.PayloadSegment.ToArray() : Array.Empty<byte>();
            await _channel.Writer.WriteAsync((e.ApplicationMessage.Topic, payload, e.ApplicationMessage.Retain), ct);
        };
        await _client.StartAsync(new ManagedMqttClientOptionsBuilder()
            .WithClientOptions(options!)
            .WithAutoReconnectDelay(TimeSpan.FromSeconds(5))
            .Build());
        var level = _qos switch { 0 => MqttQualityOfServiceLevel.AtMostOnce, 2 => MqttQualityOfServiceLevel.ExactlyOnce, _ => MqttQualityOfServiceLevel.AtLeastOnce };
        await _client.SubscribeAsync(_topics.Select(t => new MqttTopicFilterBuilder().WithTopic(t).WithQualityOfServiceLevel(level).Build()).ToList());
        _logger.LogInformation("[{Name}] PRM adapter subscribed to {Filters}; comm-loss codes {Comm}, failure codes {Fail}, ts_start offset {Offset}",
            Name, string.Join(", ", _topics), string.Join(",", _settings.CommLossCodes), string.Join(",", _settings.FailureCodes), _settings.TsStartOffset);
        _workers.Add(Task.Run(() => ConsumeLoopAsync(ct), ct));
    }

    private async Task ConsumeLoopAsync(CancellationToken ct)
    {
        await foreach (var (topic, body, retained) in _channel.Reader.ReadAllAsync(ct))
        {
            try { await ProcessAsync(topic, body, retained, ct); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { _logger.LogError(ex, "[{Name}] PRM pipeline error on {Topic}", Name, topic); }
        }
    }

    internal async Task ProcessAsync(string topic, byte[] body, bool retained, CancellationToken ct)
    {
        IngestionMetrics.MessagesReceived(Name);
        Interlocked.Increment(ref _status.MessagesReceived);
        _status.LastMessageAt = DateTimeOffset.UtcNow;
        var outcome = ProcessOne(topic, body, retained, DateTimeOffset.UtcNow, out var key, out var json, out var dlq);
        switch (outcome)
        {
            case InstrumentalHealthSubscriber.Outcome.Forward:
                if (!_sink.Enabled) return;
                try { await _sink.PublishAsync(key!, json!, ct); Interlocked.Increment(ref _status.TuplesEmitted); }
                catch (Exception ex) { Interlocked.Increment(ref _status.KafkaFailures); _logger.LogError(ex, "[{Name}] Kafka publish failed", Name); }
                break;
            case InstrumentalHealthSubscriber.Outcome.Duplicate:
                Interlocked.Increment(ref _status.HealthDuplicates);
                break;
            case InstrumentalHealthSubscriber.Outcome.DeadLetter:
                Interlocked.Increment(ref _status.DeadLettered);
                _logger.LogWarning("[{Name}] PRM message refused ({Reason}): {Detail} [{Topic}]", Name, dlq!.Reason, dlq.Detail, topic);
                if (!_sink.Enabled) return;
                try { await _sink.PublishDeadLetterAsync(key ?? topic, dlq, ct); }
                catch (Exception ex) { Interlocked.Increment(ref _status.KafkaFailures); _logger.LogError(ex, "[{Name}] DLQ publish failed", Name); }
                break;
        }
    }

    /// <summary>The pure decision for one message: forward, drop a repeated event_id, or refuse with a reason.</summary>
    public InstrumentalHealthSubscriber.Outcome ProcessOne(string topic, byte[] body, bool retained, DateTimeOffset receivedAt,
        out string? key, out string? json, out DeadLetterRecord? dlq)
    {
        key = null; json = null; dlq = null;
        var t = PrmHealthTranslator.Translate(topic, body, retained, receivedAt, _settings, _row.Username, _row.ConfigId);
        if (!t.Ok)
        {
            dlq = new DeadLetterRecord(t.Reason!, _row.ConfigId, topic, Snippet(body), receivedAt.ToUnixTimeMilliseconds(), t.Detail);
            return InstrumentalHealthSubscriber.Outcome.DeadLetter;
        }
        // event_id is the dedupe key (as Instrumental): a constant-content probe makes a repeat a Duplicate, never a Conflict
        var probe = new JsonObject
        {
            ["tenant_id"] = _settings.TenantId, ["site_id"] = _settings.SiteId,
            ["source_id"] = _settings.SourceId, ["observation_id"] = t.Row!.EventId,
        };
        if (_dedupe.Check(probe) != DedupeVerdict.New) return InstrumentalHealthSubscriber.Outcome.Duplicate;
        key = t.Key; json = t.Json;
        return InstrumentalHealthSubscriber.Outcome.Forward;
    }

    private static string Snippet(byte[] body)
    {
        var s = Encoding.UTF8.GetString(body, 0, Math.Min(body.Length, 2048));
        return body.Length > 2048 ? s + "…" : s;
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _channel.Writer.TryComplete();
        try { await Task.WhenAll(_workers); } catch { /* cancelled */ }
        if (_client is not null)
        {
            try { await _client.StopAsync(); } catch { /* best effort */ }
            _client.Dispose();
        }
        _cts.Dispose();
    }
}
