using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace OpenConnect.Docs.Cloud;

/// <summary>Telemetry for a single upstream or fallback model provider inside a worker.</summary>
public sealed record CloudProviderTargetTelemetry(
    string ProviderId,
    string Role,
    bool Healthy,
    string CircuitState,
    long TotalRequests,
    long FailedRequests,
    double FailureRate,
    long FallbackActivations,
    string? LastError = null);

/// <summary>Aggregated provider health, circuit-breaker state, failure rate, and fallback stats for one worker.</summary>
public sealed record CloudWorkerProviderTelemetry(
    string WorkerId,
    string DisplayName,
    string Status,
    bool Configured,
    bool Reachable,
    string? PrimaryProvider,
    string? ActiveModelId,
    string CircuitState,
    long TotalRequests,
    long FailedRequests,
    double FailureRate,
    long FallbackCount,
    IReadOnlyDictionary<string, long> ExecutedProviderCounts,
    IReadOnlyList<CloudProviderTargetTelemetry> Providers,
    string? StatusDetail = null);

/// <summary>Consolidated Cloud dashboard snapshot of provider health, failure rates, circuit breakers, and fallback statistics.</summary>
public sealed record CloudProviderFailoverSnapshot(
    string OverallStatus,
    DateTimeOffset CheckedAtUtc,
    long TotalRequests,
    long TotalFailures,
    double OverallFailureRate,
    long TotalFallbacks,
    IReadOnlyDictionary<string, long> ExecutedProviderBreakdown,
    IReadOnlyList<CloudWorkerProviderTelemetry> Workers);

/// <summary>
/// Probes configured inference and transcription workers for live provider health, failure rates,
/// circuit-breaker states, fallback counts, and executedProvider breakdowns.
/// Reports honest <c>unconfigured</c> or <c>unavailable</c> status when workers are absent or unreachable —
/// never fabricating synthetic healthy metrics.
/// </summary>
public sealed class CloudProviderFailoverTelemetryService
{
    private const int MaxResponseBytes = 65_536;
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);

    private readonly HttpClient _httpClient;
    private readonly IConfiguration _configuration;
    private readonly TimeProvider _timeProvider;

    public CloudProviderFailoverTelemetryService(
        HttpClient httpClient,
        IConfiguration configuration,
        TimeProvider? timeProvider = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<CloudProviderFailoverSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default)
    {
        var inferenceUri = ResolveStatsUri(
            explicitKey: "OpenConnect:Cloud:Providers:InferenceStatsEndpoint",
            workerBaseKey: "Workers:Inference:Endpoint",
            relativeStatsPath: "/internal/cloud/v1/inference/providers/stats");

        var transcriptionUri = ResolveStatsUri(
            explicitKey: "OpenConnect:Cloud:Providers:TranscriptionStatsEndpoint",
            workerBaseKey: "Workers:Transcription:Endpoint",
            relativeStatsPath: "/internal/v1/providers/stats");

        var bearerToken = FirstNonEmpty(
            _configuration["OpenConnect:Cloud:Providers:WorkerBearerToken"],
            _configuration["OPENCONNECT_WORKER_TOKEN"]);

        var inferenceTask = ProbeWorkerAsync(
            workerId: "inference",
            displayName: "Reasoning & Inference",
            endpoint: inferenceUri,
            bearerToken: bearerToken,
            cancellationToken: cancellationToken);

        var transcriptionTask = ProbeWorkerAsync(
            workerId: "transcription",
            displayName: "Realtime & Batch Transcription",
            endpoint: transcriptionUri,
            bearerToken: bearerToken,
            cancellationToken: cancellationToken);

        var workers = await Task.WhenAll(inferenceTask, transcriptionTask).ConfigureAwait(false);

        long totalRequests = 0;
        long totalFailures = 0;
        long totalFallbacks = 0;
        var executedBreakdown = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        foreach (var worker in workers)
        {
            totalRequests += worker.TotalRequests;
            totalFailures += worker.FailedRequests;
            totalFallbacks += worker.FallbackCount;
            foreach (var (provider, count) in worker.ExecutedProviderCounts)
            {
                if (count <= 0)
                    continue;
                executedBreakdown[provider] = executedBreakdown.TryGetValue(provider, out var existing)
                    ? existing + count
                    : count;
            }
        }

        var overallFailureRate = totalRequests > 0 ? Math.Clamp((double)totalFailures / totalRequests, 0d, 1d) : 0d;
        var overallStatus = DetermineOverallStatus(workers);

        return new CloudProviderFailoverSnapshot(
            OverallStatus: overallStatus,
            CheckedAtUtc: _timeProvider.GetUtcNow(),
            TotalRequests: totalRequests,
            TotalFailures: totalFailures,
            OverallFailureRate: overallFailureRate,
            TotalFallbacks: totalFallbacks,
            ExecutedProviderBreakdown: executedBreakdown,
            Workers: workers);
    }

    private Uri? ResolveStatsUri(string explicitKey, string workerBaseKey, string relativeStatsPath)
    {
        var explicitRaw = _configuration[explicitKey];
        if (!string.IsNullOrWhiteSpace(explicitRaw) &&
            Uri.TryCreate(explicitRaw.Trim(), UriKind.Absolute, out var explicitUri) &&
            (explicitUri.Scheme == Uri.UriSchemeHttps || explicitUri.Scheme == Uri.UriSchemeHttp))
        {
            return explicitUri;
        }

        var baseRaw = _configuration[workerBaseKey];
        if (!string.IsNullOrWhiteSpace(baseRaw) &&
            Uri.TryCreate(baseRaw.Trim().TrimEnd('/') + "/", UriKind.Absolute, out var baseUri) &&
            (baseUri.Scheme == Uri.UriSchemeHttps || baseUri.Scheme == Uri.UriSchemeHttp))
        {
            return new Uri(baseUri, relativeStatsPath.TrimStart('/'));
        }

        return null;
    }

    private async Task<CloudWorkerProviderTelemetry> ProbeWorkerAsync(
        string workerId,
        string displayName,
        Uri? endpoint,
        string? bearerToken,
        CancellationToken cancellationToken)
    {
        if (endpoint is null)
        {
            return new CloudWorkerProviderTelemetry(
                WorkerId: workerId,
                DisplayName: displayName,
                Status: "unconfigured",
                Configured: false,
                Reachable: false,
                PrimaryProvider: null,
                ActiveModelId: null,
                CircuitState: "unknown",
                TotalRequests: 0,
                FailedRequests: 0,
                FailureRate: 0d,
                FallbackCount: 0,
                ExecutedProviderCounts: new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase),
                Providers: Array.Empty<CloudProviderTargetTelemetry>(),
                StatusDetail: "Worker telemetry endpoint is not configured.");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(ProbeTimeout);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (!string.IsNullOrWhiteSpace(bearerToken))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
            }

            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeoutCts.Token).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return UnavailableWorker(workerId, displayName, $"Worker returned HTTP {(int)response.StatusCode}.");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            var buffer = new byte[MaxResponseBytes + 1];
            var totalRead = 0;
            while (totalRead < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(totalRead), timeoutCts.Token).ConfigureAwait(false);
                if (read == 0)
                    break;
                totalRead += read;
            }

            if (totalRead == 0 || totalRead > MaxResponseBytes)
            {
                return UnavailableWorker(workerId, displayName, "Worker telemetry payload was empty or exceeded size limit.");
            }

            using var document = JsonDocument.Parse(buffer.AsMemory(0, totalRead));
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return UnavailableWorker(workerId, displayName, "Worker telemetry payload was not a JSON object.");
            }

            return ParseWorkerPayload(workerId, displayName, document.RootElement);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return UnavailableWorker(workerId, displayName, "Worker telemetry endpoint unreachable.");
        }
    }

    internal static CloudWorkerProviderTelemetry ParseWorkerPayload(
        string workerId,
        string displayName,
        JsonElement root)
    {
        var primaryProvider = GetString(root, "primaryProvider", "primary_provider", "provider");
        var activeModelId = GetString(root, "modelId", "model_id", "activeModelId", "active_model_id");
        var circuitState = NormalizeCircuitState(GetString(root, "circuitState", "circuit_state", "circuit"));

        var providers = ParseProviders(root);
        var executedCounts = ParseExecutedProviders(root);

        var totalRequests = GetLong(root, "totalRequests", "total_requests", "requests");
        var failedRequests = GetLong(root, "failedRequests", "failed_requests", "failures");
        var fallbackCount = GetLong(root, "fallbackCount", "fallback_count", "fallbacks", "fallbackActivations", "fallback_activations");

        if (totalRequests == 0 && providers.Count > 0)
        {
            totalRequests = providers.Sum(p => p.TotalRequests);
        }

        if (failedRequests == 0 && providers.Count > 0)
        {
            failedRequests = providers.Sum(p => p.FailedRequests);
        }

        if (fallbackCount == 0 && providers.Count > 0)
        {
            fallbackCount = providers.Sum(p => p.FallbackActivations);
        }

        if (circuitState == "unknown" && providers.Count > 0)
        {
            var primary = providers.FirstOrDefault(p => string.Equals(p.Role, "primary", StringComparison.OrdinalIgnoreCase)) ?? providers[0];
            circuitState = primary.CircuitState;
        }

        if (string.IsNullOrWhiteSpace(primaryProvider) && providers.Count > 0)
        {
            primaryProvider = (providers.FirstOrDefault(p => string.Equals(p.Role, "primary", StringComparison.OrdinalIgnoreCase)) ?? providers[0]).ProviderId;
        }

        var failureRate = GetDouble(root, "failureRate", "failure_rate");
        if (failureRate is null)
        {
            failureRate = totalRequests > 0 ? Math.Clamp((double)failedRequests / totalRequests, 0d, 1d) : 0d;
        }
        else
        {
            failureRate = Math.Clamp(failureRate.Value, 0d, 1d);
        }

        var explicitHealthy = GetBool(root, "healthy", "ready");
        string status;
        if (string.Equals(circuitState, "open", StringComparison.Ordinal) || explicitHealthy == false)
        {
            status = "degraded";
        }
        else if (string.Equals(circuitState, "half_open", StringComparison.Ordinal) ||
                 providers.Any(p => !p.Healthy || p.CircuitState is "open" or "half_open"))
        {
            status = "degraded";
        }
        else
        {
            status = "healthy";
        }

        return new CloudWorkerProviderTelemetry(
            WorkerId: workerId,
            DisplayName: displayName,
            Status: status,
            Configured: true,
            Reachable: true,
            PrimaryProvider: primaryProvider,
            ActiveModelId: activeModelId,
            CircuitState: circuitState,
            TotalRequests: Math.Max(0, totalRequests),
            FailedRequests: Math.Max(0, failedRequests),
            FailureRate: failureRate.Value,
            FallbackCount: Math.Max(0, fallbackCount),
            ExecutedProviderCounts: executedCounts,
            Providers: providers,
            StatusDetail: null);
    }

    private static List<CloudProviderTargetTelemetry> ParseProviders(JsonElement root)
    {
        var list = new List<CloudProviderTargetTelemetry>();
        if (!TryGetProperty(root, out var providersEl, "providers", "targets"))
        {
            return list;
        }

        if (providersEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in providersEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;
                var id = GetString(item, "providerId", "provider_id", "provider", "name") ?? "unknown";
                list.Add(ParseSingleProvider(id, item));
            }
        }
        else if (providersEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in providersEl.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object)
                    continue;
                list.Add(ParseSingleProvider(prop.Name, prop.Value));
            }
        }

        return list;
    }

    private static CloudProviderTargetTelemetry ParseSingleProvider(string providerId, JsonElement element)
    {
        var role = GetString(element, "role") ?? "primary";
        var circuit = NormalizeCircuitState(GetString(element, "circuitState", "circuit_state", "state", "circuit"));
        var total = Math.Max(0, GetLong(element, "totalRequests", "total_requests", "requests"));
        var failed = Math.Max(0, GetLong(element, "failedRequests", "failed_requests", "failures"));
        var fallbacks = Math.Max(0, GetLong(element, "fallbackActivations", "fallback_activations", "fallbacks", "fallbackCount", "fallback_count"));
        var rate = GetDouble(element, "failureRate", "failure_rate")
            ?? (total > 0 ? Math.Clamp((double)failed / total, 0d, 1d) : 0d);
        var healthy = GetBool(element, "healthy", "ready") ?? (circuit == "closed");
        var lastError = GetString(element, "lastError", "last_error");

        return new CloudProviderTargetTelemetry(
            ProviderId: providerId,
            Role: role,
            Healthy: healthy,
            CircuitState: circuit,
            TotalRequests: total,
            FailedRequests: failed,
            FailureRate: Math.Clamp(rate, 0d, 1d),
            FallbackActivations: fallbacks,
            LastError: lastError);
    }

    private static Dictionary<string, long> ParseExecutedProviders(JsonElement root)
    {
        var map = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        if (!TryGetProperty(root, out var el, "executedProviderCounts", "executed_provider_counts", "executedProviders", "executed_providers") ||
            el.ValueKind != JsonValueKind.Object)
        {
            return map;
        }

        foreach (var prop in el.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt64(out var count) && count >= 0)
            {
                map[prop.Name] = count;
            }
        }

        return map;
    }

    private static CloudWorkerProviderTelemetry UnavailableWorker(string workerId, string displayName, string detail) =>
        new(
            WorkerId: workerId,
            DisplayName: displayName,
            Status: "unavailable",
            Configured: true,
            Reachable: false,
            PrimaryProvider: null,
            ActiveModelId: null,
            CircuitState: "unknown",
            TotalRequests: 0,
            FailedRequests: 0,
            FailureRate: 0d,
            FallbackCount: 0,
            ExecutedProviderCounts: new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase),
            Providers: Array.Empty<CloudProviderTargetTelemetry>(),
            StatusDetail: detail);

    private static string DetermineOverallStatus(IReadOnlyList<CloudWorkerProviderTelemetry> workers)
    {
        if (workers.All(w => !w.Configured))
            return "unconfigured";
        var configured = workers.Where(w => w.Configured).ToList();
        if (configured.All(w => w.Status == "unavailable"))
            return "unavailable";
        if (configured.Any(w => w.Status is "unavailable" or "degraded"))
            return "degraded";
        return "healthy";
    }

    private static string NormalizeCircuitState(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "unknown";
        return raw.Trim().ToLowerInvariant() switch
        {
            "closed" => "closed",
            "open" => "open",
            "half_open" or "half-open" or "halfopen" => "half_open",
            _ => "unknown"
        };
    }

    private static bool TryGetProperty(JsonElement obj, out JsonElement value, params string[] names)
    {
        foreach (var name in names)
        {
            if (obj.TryGetProperty(name, out value))
            {
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string? GetString(JsonElement obj, params string[] names)
    {
        if (TryGetProperty(obj, out var el, names) && el.ValueKind == JsonValueKind.String)
        {
            var s = el.GetString();
            return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        }

        return null;
    }

    private static long GetLong(JsonElement obj, params string[] names)
    {
        if (TryGetProperty(obj, out var el, names) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var val))
        {
            return val;
        }

        return 0;
    }

    private static double? GetDouble(JsonElement obj, params string[] names)
    {
        if (TryGetProperty(obj, out var el, names) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var val) && !double.IsNaN(val) && !double.IsInfinity(val))
        {
            return val;
        }

        return null;
    }

    private static bool? GetBool(JsonElement obj, params string[] names)
    {
        if (TryGetProperty(obj, out var el, names))
        {
            if (el.ValueKind == JsonValueKind.True)
                return true;
            if (el.ValueKind == JsonValueKind.False)
                return false;
        }

        return null;
    }

    private static string? FirstNonEmpty(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate.Trim();
            }
        }

        return null;
    }
}

/// <summary>Maps the operator-authenticated Cloud provider failover &amp; health telemetry endpoint.</summary>
public static class CloudProviderFailoverTelemetryEndpoints
{
    public static void MapCloudProviderFailoverTelemetry(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.MapGet("/cloud/api/v1/operator/providers/telemetry", async (
            ClaimsPrincipal principal,
            HttpContext context,
            CloudOperatorAccess operators,
            CloudProviderFailoverTelemetryService telemetry,
            CancellationToken cancellationToken) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!operators.IsAllowed(principal))
            {
                return Results.Forbid();
            }

            var snapshot = await telemetry.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            return Results.Ok(snapshot);
        }).RequireAuthorization("CloudApi");
    }
}
