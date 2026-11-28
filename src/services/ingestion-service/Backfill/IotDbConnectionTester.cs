using System.Diagnostics;
using Traverse.IngestionService.Models;

namespace Traverse.IngestionService.Backfill;

/// <summary>CHG-228: the connection test of an IOTDB data source - runs SHOW VERSION over REST v2.</summary>
public static class IotDbConnectionTester
{
    public static async Task<ConnectionTestResult> TestAsync(
        DataSourceRow row, string password, IHttpClientFactory httpFactory, CancellationToken ct)
    {
        var cfg = ProfileConfig.FromJson(row.ProfileConfig).IotdbHistory;
        if (string.IsNullOrWhiteSpace(cfg?.RestUrl))
            return new ConnectionTestResult(false, "iotdb_history.rest_url is not set", 0);
        var sw = Stopwatch.StartNew();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, row.TimeoutSeconds)));
        try
        {
            var client = new IotDbRestQueryClient(httpFactory.CreateClient(),
                new IotDbEndpoint(cfg!.RestUrl!.Trim(), row.Username, password));
            await client.QueryAsync("SHOW VERSION", cts.Token, 10);
            return new ConnectionTestResult(true, null, sw.ElapsedMilliseconds);
        }
        catch (IotDbException ex)
        {
            return new ConnectionTestResult(false, ex.Message, sw.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ConnectionTestResult(false, $"timed out after {row.TimeoutSeconds} s", sw.ElapsedMilliseconds);
        }
    }
}
