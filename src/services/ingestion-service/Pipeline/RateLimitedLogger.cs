namespace Traverse.IngestionService.Pipeline;

/// <summary>At most one log line per key per 30 s: the metrics carry the exact counts.</summary>
public sealed class RateLimitedLogger
{
    private const long QuietMs = 30_000;
    private readonly Dictionary<string, long> _lastTicks = new();
    private readonly ILogger _logger;

    public RateLimitedLogger(ILogger logger) => _logger = logger;

    public void Log(string key, LogLevel level, string template, params object?[] args)
    {
        var now = Environment.TickCount64;
        lock (_lastTicks)
        {
            if (_lastTicks.TryGetValue(key, out var last) && now - last < QuietMs) return;
            _lastTicks[key] = now;
        }
        _logger.Log(level, template, args);
    }
}
