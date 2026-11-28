// CHG-233: the JobManager REST plumbing of CplmRecomputeService, moved out of CplmRecomputeService.cs unchanged (400-500 line
// rule), plus the job-state read that GetStatusAsync and the backfill monitor share (one client for every Flink call).
using System.Net.Http.Headers;
using System.Text.Json;

namespace Traverse.CplmApi.Services;

public sealed partial class CplmRecomputeService
{
    public Task<string> GetJobStateAsync(string jobId, CancellationToken ct) => ReadJobStateAsync(jobId, ct);

    /// <summary>CHG-233 (final review, minor b): PATCH /jobs/{id}?mode=cancel on the same JobManager client. 202 = taken,
    /// 404 = Flink no longer knows the job (it ended and aged out): both true. Anything else, or no answer, is false.</summary>
    public async Task<bool> CancelJobAsync(string jobId, CancellationToken ct)
    {
        try
        {
            using var res = await CreateClient().SendAsync(new HttpRequestMessage(HttpMethod.Patch, $"/jobs/{jobId}?mode=cancel"), ct);
            if (res.IsSuccessStatusCode || res.StatusCode == System.Net.HttpStatusCode.NotFound) return true;
            _logger.LogWarning("Flink refused to cancel job {JobId}: {Status} {Body}", jobId, (int)res.StatusCode, Trim(await res.Content.ReadAsStringAsync(ct)));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not cancel Flink job {JobId}", jobId);
        }
        return false;
    }

    /// <summary>GET /jobs/{id}: the job's state; ARCHIVED for a 404 (see below); UNKNOWN when Flink cannot be read.</summary>
    private async Task<string> ReadJobStateAsync(string jobId, CancellationToken ct)
    {
        var client = CreateClient();
        var state = "UNKNOWN";
        try
        {
            var res = await client.GetAsync($"/jobs/{jobId}", ct);
            if (res.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
                state = doc.RootElement.TryGetProperty("state", out var s) ? s.GetString() ?? "UNKNOWN" : "UNKNOWN";
            }
            else if (res.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                // P2-16 - Flink archives finished jobs; a 404 previously left the
                // state UNKNOWN/finished:false FOREVER and the UI polled endlessly.
                // A 404 for a job we ourselves submitted means it reached a
                // terminal state and aged out of the REST cache. Whether it
                // SUCCEEDED is answered by the evidence store, not by Flink.
                state = "ARCHIVED";
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read recompute job {JobId}", jobId);
        }
        return state;
    }

    /// <summary>
    /// Uploads the mounted jar to the JobManager once per process (or after a
    /// cluster restart clears uploads) and caches its id.
    /// </summary>
    private async Task<string> EnsureJarUploadedAsync(CancellationToken ct)
    {
        if (_cachedJarId is not null) return _cachedJarId;
        await _uploadLock.WaitAsync(ct);
        try
        {
            if (_cachedJarId is not null) return _cachedJarId;
            var client = CreateClient();

            if (!File.Exists(_options.JarPath))
                throw new InvalidOperationException(
                    $"Recompute needs the Flink jar mounted at {_options.JarPath}. " +
                    "Add the bind mount to the ams-api service (see docker-compose.yml).");

            // Stamp the upload with the local jar's build time. Reusing whatever
            // "ams-flink" jar happened to be on the cluster silently pins recompute
            // to a stale build: an older jar simply ignores newly added arguments,
            // so the job succeeds while doing the wrong thing — which is exactly
            // how the window-offset fix appeared not to work.
            var stamp = File.GetLastWriteTimeUtc(_options.JarPath).ToString("yyyyMMddHHmmss");
            var expectedName = $"ams-flink-{stamp}.jar";

            try
            {
                var list = await client.GetAsync("/jars", ct);
                if (list.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(await list.Content.ReadAsStringAsync(ct));
                    if (doc.RootElement.TryGetProperty("files", out var files))
                    {
                        foreach (var f in files.EnumerateArray())
                        {
                            var name = f.TryGetProperty("name", out var n) ? n.GetString() : null;
                            var id = f.TryGetProperty("id", out var i) ? i.GetString() : null;
                            if (id is not null && string.Equals(name, expectedName, StringComparison.OrdinalIgnoreCase))
                            {
                                _logger.LogInformation("Reusing uploaded Flink jar {Name}", expectedName);
                                return _cachedJarId = id;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not list Flink jars; will upload");
            }

            using var content = new MultipartFormDataContent();
            await using var stream = File.OpenRead(_options.JarPath);
            var file = new StreamContent(stream);
            file.Headers.ContentType = new MediaTypeHeaderValue("application/x-java-archive");
            content.Add(file, "jarfile", expectedName);

            var upload = await client.PostAsync("/jars/upload", content, ct);
            upload.EnsureSuccessStatusCode();
            using var uploadDoc = JsonDocument.Parse(await upload.Content.ReadAsStringAsync(ct));
            // filename comes back as a full path; the id is its last segment.
            var filename = uploadDoc.RootElement.TryGetProperty("filename", out var fn) ? fn.GetString() : null;
            var jarId = filename?.Split('/').LastOrDefault();
            if (string.IsNullOrWhiteSpace(jarId))
                throw new InvalidOperationException("Flink accepted the jar upload but returned no filename.");

            _logger.LogInformation("Uploaded Flink jar for recompute: {JarId}", jarId);
            return _cachedJarId = jarId;
        }
        finally
        {
            _uploadLock.Release();
        }
    }

    private HttpClient? _jobManagerClient;

    private HttpClient CreateClient()
    {
        // RES-01 / v2.5 (2C.2): a plain client - the factory's default resilience pipeline (10 s attempt,
        // 30 s total) cannot be exempted per client on .NET 8 and aborted both the ~45 MB jar upload and a
        // /jars/:id/run whose job-graph build (the replay's driver-side reads) takes tens of seconds.
        // One upstream, one long-lived client, a six-minute ceiling; failures surface as SUBMIT_FAILED / 502.
        if (_jobManagerClient is null)
        {
            var baseUrl = (_config["Flink:JobManagerUrl"] ?? "http://ams-flink-jobmanager:8081").TrimEnd('/') + "/";
            _jobManagerClient = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(10) })
            {
                BaseAddress = new Uri(baseUrl),
                Timeout = TimeSpan.FromMinutes(6),
            };
        }
        return _jobManagerClient;
    }

    private static string Trim(string s) => s.Length <= 400 ? s : s[..400] + "…";
}
