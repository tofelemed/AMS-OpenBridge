using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Traverse.IngestionService.Models;
using Traverse.IngestionService.Pipeline;
using Traverse.IngestionService.Services;

namespace Traverse.Tests.IngestionService.Throughput;

/// <summary>A Kafka stand-in whose two topics can be frozen (nothing is acknowledged) or made to fail.</summary>
internal sealed class GateSink : ILoopSampleSink
{
    private volatile TaskCompletionSource _samples = Open(), _letters = Open();
    public readonly ConcurrentQueue<LoopTuple> Delivered = new();
    public readonly ConcurrentQueue<(string Key, DeadLetterRecord Record)> DeadLetters = new();
    /// <summary>Asked once per sample attempt; true = this attempt is refused by Kafka.</summary>
    public Func<LoopTuple, bool> Refuse = _ => false;
    /// <summary>What a refused attempt throws.</summary>
    public Func<Exception> Refusal = () => new InvalidOperationException("broker refused");
    public int SampleAttempts, InFlight, MaxInFlight;
    public bool Enabled { get; init; } = true;

    private static TaskCompletionSource Open() { var t = Closed(); t.SetResult(); return t; }
    private static TaskCompletionSource Closed() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    public void FreezeSamples() => _samples = Closed();
    public void ReleaseSamples() => _samples.TrySetResult();
    public void FreezeDeadLetters() => _letters = Closed();
    public void ReleaseDeadLetters() => _letters.TrySetResult();

    public async Task PublishTupleAsync(LoopTuple tuple, CancellationToken ct)
    {
        Interlocked.Increment(ref SampleAttempts);
        var now = Interlocked.Increment(ref InFlight);
        lock (this) MaxInFlight = Math.Max(MaxInFlight, now);
        try
        {
            await _samples.Task.WaitAsync(ct);
            if (Refuse(tuple)) throw Refusal();
            Delivered.Enqueue(tuple);
        }
        finally { Interlocked.Decrement(ref InFlight); }
    }

    public async Task PublishDeadLetterAsync(string key, DeadLetterRecord record, CancellationToken ct)
    {
        await _letters.Task.WaitAsync(ct);
        DeadLetters.Enqueue((key, record));
    }
}

internal sealed class ListLogger : ILogger
{
    public readonly ConcurrentQueue<(LogLevel Level, string Text)> Lines = new();
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> format) =>
        Lines.Enqueue((level, format(state, ex)));
}

internal static class Rig
{
    public static readonly RegistryLoop Loop = new("FIC10302", null, "hdpe", "section_100", "u1001", "FIC", true);
    public static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public static LoopTuple Sample(string loop, long eventTs, long? ingestTs = null) => new(loop, eventTs, ingestTs ?? eventTs,
        1, 2, 3, null, "AUT", "GOOD", "FIC", "hdpe", null, null, null, "FCS0101", new Dictionary<string, double>());

    public static byte[] Body(double value, long ts, string? area = null) => Encoding.UTF8.GetBytes(
        $"{{\"value\":{value.ToString(CultureInfo.InvariantCulture)},\"quality\":\"GOOD\",\"ts\":{ts}" +
        (area is null ? "}" : $",\"area\":\"{area}\"}}"));

    public static string Topic(string loop, string param) => $"OT/HDPE/FCS0101/Flow/{loop}/PIDParams/{param}";

    /// <summary>Never opened by the message path; every write to it fails fast.</summary>
    public static NpgsqlDataSource DeadDb() =>
        NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Username=x;Password=x;Database=x;Timeout=1");

    /// <summary>Polls instead of sleeping a fixed time.</summary>
    public static async Task<bool> Until(Func<bool> done, int ms = 5000)
    {
        for (var until = Environment.TickCount64 + ms; Environment.TickCount64 < until; await Task.Delay(10))
            if (done()) return true;
        return done();
    }
}
