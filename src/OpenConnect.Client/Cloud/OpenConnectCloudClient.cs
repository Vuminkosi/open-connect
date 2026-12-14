using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace OpenConnect.Client.Cloud;

public sealed partial class OpenConnectCloudClient : IOpenConnectCloudClient
{
    private const int MaxStandardResponseBytes = 2 * 1024 * 1024;
    private const int MaxVoiceResponseBytes = 12 * 1024 * 1024;
    private const int MaxProblemResponseBytes = 64 * 1024;
    private const int MaxDetailLength = 512;

    private static readonly TimeSpan MaxEnvelopeDeadline = TimeSpan.FromMinutes(5);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly Regex W3CTraceparentPattern = new(
        "^00-(?!0{32}$)[0-9a-f]{32}-(?!0{16}$)[0-9a-f]{16}-[0-9a-f]{2}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly HttpClient _httpClient;
    private readonly OpenConnectCloudOptions _options;
    private readonly IOpenConnectCloudEgressApproval? _egressApproval;
    private readonly IOpenConnectCloudCredentialProvider? _credentialProvider;

    public OpenConnectCloudClient(HttpClient httpClient, IOptions<OpenConnectCloudOptions> options)
        : this(httpClient, options, egressApproval: null, credentialProvider: null)
    {
    }

    [ActivatorUtilitiesConstructor]
    public OpenConnectCloudClient(
        HttpClient httpClient,
        IOptions<OpenConnectCloudOptions> options,
        IOpenConnectCloudEgressApproval? egressApproval = null,
        IOpenConnectCloudCredentialProvider? credentialProvider = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value ?? throw new ArgumentNullException(nameof(options));
        _options.Validate();
        _egressApproval = egressApproval;
        _credentialProvider = credentialProvider;

        if (_options.Authentication == CloudAuthenticationMode.WorkloadCredential && _credentialProvider is null)
        {
            throw new ArgumentException(
                "WorkloadCredential authentication requires an IOpenConnectCloudCredentialProvider.",
                nameof(credentialProvider));
        }
    }

    private Uri EffectiveEndpoint => _httpClient.BaseAddress ?? _options.Endpoint!;

    private async ValueTask RequireEgressApprovalAsync(string capability, CancellationToken cancellationToken)
    {
        if (!_options.RequirePrivacyEgressApproval)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (_egressApproval is null)
        {
            throw new OpenConnectCloudException(
                HttpStatusCode.Forbidden,
                "egress_approval_required",
                "Privacy egress approval is required before content is sent to OpenConnect Cloud",
                detail: "Register an IOpenConnectCloudEgressApproval or set RequirePrivacyEgressApproval to false.");
        }

        bool approved;
        try
        {
            approved = await _egressApproval.ApproveAsync(new CloudEgressRequest(capability, EffectiveEndpoint), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            throw new OpenConnectCloudException(
                HttpStatusCode.Forbidden,
                "egress_approval_failed",
                "Privacy egress approval could not be obtained");
        }

        if (!approved)
        {
            throw new OpenConnectCloudException(
                HttpStatusCode.Forbidden,
                "egress_approval_denied",
                "Privacy egress approval was denied");
        }
    }

    public Task<CloudReadinessResult> GetHealthReadyAsync(CancellationToken cancellationToken = default) =>
        SendGetAsync<CloudReadinessResult>("cloud/v1/health/ready", MaxStandardResponseBytes, cancellationToken);

    public async Task<CloudCapabilitiesResult> GetCapabilitiesAsync(CancellationToken cancellationToken = default)
    {
        using var request = await CreateRequestAsync(HttpMethod.Get, "cloud/v1/capabilities", cancellationToken).ConfigureAwait(false);
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);

        var payload = await ReadBoundedBytesAsync(response.Content, MaxStandardResponseBytes, cancellationToken).ConfigureAwait(false);
        var traceId = GetHeaderValue(response, "x-trace-id");
        return ParseCapabilitiesResult(payload, traceId);
    }

    public Task<CloudClassificationResponse> ClassifyAsync(CloudClassificationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Input);

        var hasText = !string.IsNullOrEmpty(request.Input.Text);
        var hasRef = !string.IsNullOrEmpty(request.Input.InputRef);
        if (hasText == hasRef)
        {
            throw new ArgumentException("Classification input must specify exactly one of Text or InputRef.", nameof(request));
        }

        if (hasText && request.Input.Text!.Length > 20_000)
        {
            throw new ArgumentException("Classification text must be at most 20000 characters.", nameof(request));
        }

        if (hasRef && request.Input.InputRef!.Length > 2_048)
        {
            throw new ArgumentException("Classification inputRef must be at most 2048 characters.", nameof(request));
        }

        var envelope = new
        {
            schemaVersion = "openconnect.cloud.classification/v2",
            requestId = ResolveRequestId(request.RequestId),
            capability = "classification.classify",
            expiresAt = FormatExpiresAt(request.ExpiresAtUtc),
            configuration = request.Configuration,
            input = request.Input,
        };

        return SendPostAsync<CloudClassificationResponse>("cloud/v1/classification", "classification.classify", envelope, MaxStandardResponseBytes, cancellationToken);
    }

    public Task<CloudChatResponse> ChatAsync(CloudChatRequest request, CancellationToken cancellationToken = default)
    {
        ValidateChatRequest(request);
        var requestId = ResolveRequestId(request.RequestId);

        var envelope = new
        {
            schemaVersion = "openconnect.cloud.inference/v1",
            requestId,
            capability = "inference.chat",
            expiresAt = FormatExpiresAt(request.ExpiresAtUtc),
            modelId = request.ModelId,
            input = request.Input,
        };

        return SendChatPostAsync(envelope, request, requestId, cancellationToken);
    }

    public async IAsyncEnumerable<CloudChatStreamEvent> StreamChatAsync(
        CloudChatRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ValidateChatRequest(request);

        var resolvedRequestId = ResolveRequestId(request.RequestId);
        var streamInput = request.Input with { Stream = true };
        var envelope = new
        {
            schemaVersion = "openconnect.cloud.inference/v1",
            requestId = resolvedRequestId,
            capability = "inference.chat",
            expiresAt = FormatExpiresAt(request.ExpiresAtUtc),
            modelId = request.ModelId,
            input = streamInput,
        };

        await RequireEgressApprovalAsync("inference.chat", cancellationToken).ConfigureAwait(false);
        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(envelope, JsonOptions);
        using var httpRequest = await CreateRequestAsync(HttpMethod.Post, "cloud/v1/inference/chat", cancellationToken).ConfigureAwait(false);
        httpRequest.Headers.Accept.Clear();
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        httpRequest.Content = new ByteArrayContent(jsonBytes);
        httpRequest.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json")
        {
            CharSet = Encoding.UTF8.WebName,
        };

        using var response = await _httpClient.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);

        var mediaType = response.Content.Headers.ContentType?.MediaType;
        var headerTraceId = GetHeaderValue(response, "x-trace-id");

        // When the server enforces a full-output screening policy and returns buffered JSON,
        // emit honest buffered-mode events with exactly one terminal Completed event.
        if (!string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            var finishReason = GetFinishReason(response);
            var buffered = await ReadJsonAsync<CloudChatResponse>(response.Content, MaxStandardResponseBytes, cancellationToken).ConfigureAwait(false);
            if (buffered.SchemaVersion != "openconnect.cloud.inference.result/v1" ||
                !string.Equals(buffered.RequestId, resolvedRequestId, StringComparison.Ordinal) ||
                !string.Equals(buffered.ModelId, request.ModelId, StringComparison.Ordinal))
            {
                throw new InvalidDataException("Buffered inference response does not match the active request.");
            }
            ValidateToolResponse(buffered, request, resolvedRequestId, finishReason);
            var traceId = string.IsNullOrWhiteSpace(buffered.TraceId) ? headerTraceId : buffered.TraceId;
            yield return new CloudChatStreamEvent(
                "openconnect.cloud.inference.stream/v1",
                buffered.RequestId,
                ClaimId: null,
                buffered.ModelId,
                traceId,
                CloudChatStreamEventKind.Started,
                Sequence: 0,
                Mode: "buffered");

            var nextSeq = 1;
            if (!string.IsNullOrEmpty(buffered.Output))
            {
                yield return new CloudChatStreamEvent(
                    "openconnect.cloud.inference.stream/v1",
                    buffered.RequestId,
                    ClaimId: null,
                    buffered.ModelId,
                    traceId,
                    CloudChatStreamEventKind.Delta,
                    Sequence: nextSeq++,
                    Delta: buffered.Output,
                    Mode: "buffered");
            }

            yield return new CloudChatStreamEvent(
                "openconnect.cloud.inference.stream/v1",
                buffered.RequestId,
                ClaimId: null,
                buffered.ModelId,
                traceId,
                CloudChatStreamEventKind.Completed,
                Sequence: nextSeq,
                Usage: buffered.Usage,
                Mode: "buffered")
            { FinishReason = finishReason, ToolCalls = buffered.ToolCalls };
            yield break;
        }

        if (request.Input.Tools is { Count: > 0 })
            throw new InvalidDataException("Incremental tool-call responses are not supported.");
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);

        var totalBytes = 0;
        var expectedSeq = 0;
        var sawTerminal = false;
        string? boundClaimId = null;

        await foreach (var line in ReadBoundedStreamLinesAsync(reader, cancellationToken).ConfigureAwait(false))
        {
            totalBytes += Encoding.UTF8.GetByteCount(line) + 1;
            if (totalBytes > MaxStandardResponseBytes)
            {
                throw new InvalidDataException($"The OpenConnect Cloud stream exceeded the maximum allowed size of {MaxStandardResponseBytes} bytes.");
            }

            if (!line.StartsWith("data:", StringComparison.Ordinal))
            {
                continue;
            }

            var dataPayload = line["data:".Length..].Trim();
            if (string.IsNullOrEmpty(dataPayload) || string.Equals(dataPayload, "[DONE]", StringComparison.Ordinal))
            {
                continue;
            }

            var parsed = ParseStreamEvent(dataPayload, headerTraceId);
            if (parsed.Usage is { } usage && usage.OutputTokens > request.Input.MaxTokens)
                throw new InvalidDataException("Stream token usage exceeds the requested output limit.");
            if (parsed.SchemaVersion != "openconnect.cloud.inference.stream/v1" ||
                !string.Equals(parsed.RequestId, resolvedRequestId, StringComparison.Ordinal) ||
                !string.Equals(parsed.ModelId, request.ModelId, StringComparison.Ordinal))
            {
                throw new InvalidDataException("Stream event does not match the active request.");
            }

            if (string.IsNullOrWhiteSpace(parsed.ClaimId))
            {
                throw new InvalidDataException("Stream event claimId is required.");
            }
            if (boundClaimId is null)
            {
                boundClaimId = parsed.ClaimId;
            }
            else if (!string.Equals(boundClaimId, parsed.ClaimId, StringComparison.Ordinal))
            {
                throw new InvalidDataException("Stream event claimId changed mid-stream.");
            }

            if (parsed.Sequence != expectedSeq)
            {
                throw new InvalidDataException("Stream event sequence is not contiguous.");
            }

            if ((expectedSeq == 0 && parsed.Kind is not (CloudChatStreamEventKind.Started or CloudChatStreamEventKind.Canceled)) ||
                (expectedSeq != 0 && parsed.Kind == CloudChatStreamEventKind.Started))
                throw new InvalidDataException("Stream event order is invalid.");

            expectedSeq = parsed.Sequence + 1;

            if (sawTerminal)
            {
                throw new InvalidDataException("Stream emitted an event after a terminal event.");
            }

            if (parsed.Kind is CloudChatStreamEventKind.Completed or CloudChatStreamEventKind.Error or CloudChatStreamEventKind.Canceled)
            {
                sawTerminal = true;
            }

            yield return parsed;

            if (sawTerminal)
            {
                yield break;
            }
        }

        if (!sawTerminal)
        {
            yield return new CloudChatStreamEvent(
                "openconnect.cloud.inference.stream/v1",
                resolvedRequestId,
                boundClaimId,
                request.ModelId,
                headerTraceId,
                cancellationToken.IsCancellationRequested ? CloudChatStreamEventKind.Canceled : CloudChatStreamEventKind.Error,
                expectedSeq,
                ErrorCode: cancellationToken.IsCancellationRequested ? "canceled" : "stream_truncated",
                ErrorReason: cancellationToken.IsCancellationRequested
                    ? "Stream canceled by caller."
                    : "Stream ended before a terminal event was received.");
        }
    }

    private static async IAsyncEnumerable<string> ReadBoundedStreamLinesAsync(
        StreamReader reader,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var buffer = new char[4096];
        var line = new StringBuilder();
        while (true)
        {
            var count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (count == 0)
                break;
            for (var i = 0; i < count; i++)
            {
                if (buffer[i] == '\n')
                {
                    if (line.Length > 0 && line[^1] == '\r')
                        line.Length--;
                    yield return line.ToString();
                    line.Clear();
                }
                else
                {
                    if (line.Length >= MaxStandardResponseBytes)
                        throw new InvalidDataException("The OpenConnect Cloud stream line exceeded the maximum allowed size.");
                    line.Append(buffer[i]);
                }
            }
        }
        if (line.Length > 0)
            yield return line.ToString();
    }

    private static void ValidateChatRequest(CloudChatRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Input);

        if (string.IsNullOrWhiteSpace(request.ModelId) || request.ModelId.Length > 256)
        {
            throw new ArgumentException("ModelId must contain 1 to 256 characters.", nameof(request));
        }

        if (request.Input.Messages is null || request.Input.Messages.Count is < 1 or > 64)
        {
            throw new ArgumentException("Chat input must contain between 1 and 64 messages.", nameof(request));
        }

        foreach (var message in request.Input.Messages)
        {
            if (message is null || string.IsNullOrWhiteSpace(message.Role) || message.Content is null || message.Content.Length > 32_768)
            {
                throw new ArgumentException("Each chat message must specify a role and content of at most 32768 characters.", nameof(request));
            }
        }

        if (request.Input.MaxTokens is < 1 or > 4_096)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "MaxTokens must be between 1 and 4096.");
        }

        if (request.Input.ToolChoice is not null && request.Input.ToolChoice is not ("auto" or "none" or "required"))
            throw new ArgumentException("Tool choice is invalid.", nameof(request));
        if (request.Input.Tools is null)
        {
            if (request.Input.ToolChoice is not null)
                throw new ArgumentException("Tool choice requires tools.", nameof(request));
            return;
        }
        if (request.Input.Tools.Count is < 1 or > 64)
            throw new ArgumentException("Between 1 and 64 tools are required.", nameof(request));
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in request.Input.Tools)
        {
            if (tool is null || tool.Type != "function" || tool.Function is null ||
                string.IsNullOrEmpty(tool.Function.Name) || tool.Function.Name.Length > 64 ||
                tool.Function.Name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')) ||
                !names.Add(tool.Function.Name) || tool.Function.Description?.Length > 8192 ||
                tool.Function.Parameters.ValueKind != JsonValueKind.Object ||
                !tool.Function.Parameters.TryGetProperty("type", out var kind) || kind.ValueKind != JsonValueKind.String || kind.GetString() != "object")
                throw new ArgumentException("Tool definition is invalid.", nameof(request));
        }
    }

    private static CloudChatStreamEvent ParseStreamEvent(
        string json,
        string? headerTraceId)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("Stream event payload must be a JSON object.");
        }

        var kindText = TryGetString(root, "kind") ?? TryGetString(root, "type") ?? string.Empty;
        var kind = kindText.ToLowerInvariant() switch
        {
            "started" => CloudChatStreamEventKind.Started,
            "delta" => CloudChatStreamEventKind.Delta,
            "completed" => CloudChatStreamEventKind.Completed,
            "error" => CloudChatStreamEventKind.Error,
            "canceled" or "cancelled" => CloudChatStreamEventKind.Canceled,
            _ => throw new InvalidDataException($"Unsupported stream event kind '{kindText}'.")
        };

        var schemaVersion = TryGetString(root, "schemaVersion") ?? string.Empty;
        var requestId = TryGetString(root, "requestId") ?? string.Empty;
        var claimId = TryGetString(root, "claimId");
        var modelId = TryGetString(root, "modelId") ?? string.Empty;
        var traceId = TryGetString(root, "traceId") ?? headerTraceId;
        var sequence = root.TryGetProperty("sequence", out var seqEl) && seqEl.ValueKind == JsonValueKind.Number && seqEl.TryGetInt32(out var seq)
            ? seq
            : -1;
        var delta = TryGetString(root, "delta");
        var mode = TryGetString(root, "mode");
        var errorCode = TryGetString(root, "errorCode") ?? TryGetString(root, "code");
        var errorReason = TryGetString(root, "errorReason") ?? TryGetString(root, "reason");

        CloudTokenUsage? usage = null;
        if (root.TryGetProperty("usage", out var usageEl) && usageEl.ValueKind != JsonValueKind.Null)
        {
            if (usageEl.ValueKind != JsonValueKind.Object ||
                !usageEl.TryGetProperty("inputTokens", out var inEl) || inEl.ValueKind != JsonValueKind.Number || !inEl.TryGetInt32(out var inTok) || inTok < 0 ||
                !usageEl.TryGetProperty("outputTokens", out var outEl) || outEl.ValueKind != JsonValueKind.Number || !outEl.TryGetInt32(out var outTok) || outTok < 0)
                throw new InvalidDataException("Stream token usage is invalid.");
            usage = new CloudTokenUsage(inTok, outTok);
        }

        return new CloudChatStreamEvent(
            schemaVersion,
            requestId,
            claimId,
            modelId,
            traceId,
            kind,
            sequence,
            delta,
            usage,
            mode,
            errorCode,
            errorReason);
    }

    public Task<CloudLiveUIPlanResponse> PlanLiveUIAsync(CloudLiveUIPlanRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Input);
        ArgumentNullException.ThrowIfNull(request.Input.Context);
        ArgumentNullException.ThrowIfNull(request.Input.Generation);

        if (string.IsNullOrWhiteSpace(request.Input.SchemaVersion) || request.Input.SchemaVersion.Length > 32)
        {
            throw new ArgumentException("LiveUI input schemaVersion must contain 1 to 32 characters.", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.Input.Intent) || request.Input.Intent.Length > 8_000)
        {
            throw new ArgumentException("LiveUI intent must contain 1 to 8000 characters.", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.Input.Context.Route) || request.Input.Context.Route.Length > 256)
        {
            throw new ArgumentException("LiveUI context route must contain 1 to 256 characters.", nameof(request));
        }

        if (request.Input.Context.AvailableActions is null || request.Input.Context.AvailableActions.Count > 256)
        {
            throw new ArgumentException("LiveUI availableActions must contain at most 256 actions.", nameof(request));
        }

        if (request.Input.Generation.MaxActions is < 1 or > 32)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "LiveUI MaxActions must be between 1 and 32.");
        }

        if (request.Input.Generation.MaxOutputTokens is < 16 or > 512)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "LiveUI MaxOutputTokens must be between 16 and 512.");
        }

        var envelope = new
        {
            schemaVersion = "openconnect.cloud.liveui/v1",
            requestId = ResolveRequestId(request.RequestId),
            capability = "inference.liveui",
            expiresAt = FormatExpiresAt(request.ExpiresAtUtc),
            input = request.Input,
        };

        return SendPostAsync<CloudLiveUIPlanResponse>("cloud/v1/liveui/plan", "inference.liveui", envelope, MaxStandardResponseBytes, cancellationToken);
    }

    public Task<CloudSpeechSynthesisResponse> SynthesizeSpeechAsync(CloudSpeechSynthesisRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Input);

        if (string.IsNullOrWhiteSpace(request.Input.Text) || request.Input.Text.Length > 2_000)
        {
            throw new ArgumentException("Speech synthesis text must contain 1 to 2000 non-whitespace characters.", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.Input.VoiceId) || request.Input.VoiceId.Length > 64)
        {
            throw new ArgumentException("Speech synthesis voiceId must contain 1 to 64 characters.", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.Input.Locale) || request.Input.Locale.Length > 16)
        {
            throw new ArgumentException("Speech synthesis locale must contain 1 to 16 characters.", nameof(request));
        }

        if (request.Input.Format is not ("wav" or "pcm"))
        {
            throw new ArgumentException("Speech synthesis format must be 'wav' or 'pcm'.", nameof(request));
        }

        var envelope = new
        {
            schemaVersion = "openconnect.cloud.voice-synthesis/v1",
            requestId = ResolveRequestId(request.RequestId),
            capability = "voice.synthesize",
            expiresAt = FormatExpiresAt(request.ExpiresAtUtc),
            input = request.Input,
        };

        return SendPostAsync<CloudSpeechSynthesisResponse>("cloud/v1/voice/synthesis", "voice.synthesize", envelope, MaxVoiceResponseBytes, cancellationToken);
    }

    public Task<CloudAnalyticsResponse> AnalyzeAsync(CloudAnalyticsRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Input);

        var input = request.Input;
        if (string.IsNullOrEmpty(input.Feature) || input.Feature.Length > 128)
            throw new ArgumentException("Analytics feature must contain 1 to 128 characters.", nameof(request));
        if (string.IsNullOrEmpty(input.Unit) || input.Unit.Length > 64)
            throw new ArgumentException("Analytics unit must contain 1 to 64 characters.", nameof(request));
        if (string.IsNullOrEmpty(input.Lineage) || input.Lineage.Length > 256)
            throw new ArgumentException("Analytics lineage must contain 1 to 256 characters.", nameof(request));
        if (input.Values is null || input.Values.Count > 10_000)
            throw new ArgumentException("Analytics values must be provided and contain at most 10000 items.", nameof(request));
        foreach (var value in input.Values)
        {
            if (value is { } v && (!double.IsFinite(v) || v < -1e150 || v > 1e150))
                throw new ArgumentOutOfRangeException(nameof(request), "Analytics values must be finite numbers between -1e150 and 1e150.");
        }
        if (input.Threshold is { } threshold && (!double.IsFinite(threshold) || threshold <= 0 || threshold > 100))
            throw new ArgumentOutOfRangeException(nameof(request), "Analytics threshold must be greater than 0 and at most 100.");

        if (input.Forecast is { } forecast)
        {
            if (forecast.Timestamps is null || forecast.Timestamps.Count > 10_000)
                throw new ArgumentException("Analytics forecast timestamps must be provided and contain at most 10000 items.", nameof(request));
            foreach (var ts in forecast.Timestamps)
            {
                if (string.IsNullOrEmpty(ts) || !IsoUtcMillisPattern.IsMatch(ts))
                    throw new ArgumentException("Each forecast timestamp must use UTC format YYYY-MM-DDTHH:MM:SS.sssZ.", nameof(request));
            }
            if (forecast.IntervalSeconds is < 1 or > 31_536_000)
                throw new ArgumentOutOfRangeException(nameof(request), "Analytics forecast intervalSeconds must be between 1 and 31536000.");
            if (forecast.SeasonalPeriod is < 1 or > 365)
                throw new ArgumentOutOfRangeException(nameof(request), "Analytics forecast seasonalPeriod must be between 1 and 365.");
            if (forecast.Horizon is < 1 or > 100)
                throw new ArgumentOutOfRangeException(nameof(request), "Analytics forecast horizon must be between 1 and 100.");
        }

        var envelope = new
        {
            schemaVersion = "openconnect.cloud.analytics/v1",
            requestId = ResolveRequestId(request.RequestId),
            capability = "analytics.analyze",
            expiresAt = FormatExpiresAt(request.ExpiresAtUtc),
            input,
        };

        return SendPostAsync<CloudAnalyticsResponse>("cloud/v1/analytics", "analytics.analyze", envelope, MaxStandardResponseBytes, cancellationToken);
    }

    public Task<CloudKnowledgeEmbedResponse> EmbedKnowledgeAsync(CloudKnowledgeEmbedRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Input);

        var input = request.Input;
        if (input.InputKind is not ("query" or "passage"))
            throw new ArgumentException("Knowledge embedding inputKind must be 'query' or 'passage'.", nameof(request));
        if (input.Texts is null || input.Texts.Count is < 1 or > 32)
            throw new ArgumentException("Knowledge embedding texts must contain between 1 and 32 items.", nameof(request));

        var totalScalars = 0;
        foreach (var text in input.Texts)
        {
            if (string.IsNullOrEmpty(text) || text.Length > 8_192)
                throw new ArgumentException("Each knowledge embedding text must contain 1 to 8192 characters.", nameof(request));
            totalScalars += text.EnumerateRunes().Count();
            if (totalScalars > 65_536)
                throw new ArgumentException("Knowledge embedding batch exceeds maximum of 65536 Unicode scalar values.", nameof(request));
        }

        var envelope = new
        {
            schemaVersion = "openconnect.cloud.knowledge-embed/v1",
            requestId = ResolveRequestId(request.RequestId),
            capability = "knowledge.embed",
            expiresAt = FormatExpiresAt(request.ExpiresAtUtc),
            input,
        };

        return SendPostAsync<CloudKnowledgeEmbedResponse>("cloud/v1/knowledge/embeddings", "knowledge.embed", envelope, MaxStandardResponseBytes, cancellationToken);
    }

    private static readonly Regex IsoUtcMillisPattern = new(
        @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private async Task<T> SendGetAsync<T>(string relativePath, int maxResponseBytes, CancellationToken cancellationToken)
    {
        using var request = await CreateRequestAsync(HttpMethod.Get, relativePath, cancellationToken).ConfigureAwait(false);
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        return await ReadJsonAsync<T>(response.Content, maxResponseBytes, cancellationToken).ConfigureAwait(false);
    }

    private async Task<CloudChatResponse> SendChatPostAsync(object payload, CloudChatRequest chatRequest, string requestId, CancellationToken cancellationToken)
    {
        await RequireEgressApprovalAsync("inference.chat", cancellationToken).ConfigureAwait(false);
        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        using var request = await CreateRequestAsync(HttpMethod.Post, "cloud/v1/inference/chat", cancellationToken).ConfigureAwait(false);
        request.Content = new ByteArrayContent(jsonBytes);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = Encoding.UTF8.WebName };
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        var result = await ReadJsonAsync<CloudChatResponse>(response.Content, MaxStandardResponseBytes, cancellationToken).ConfigureAwait(false);
        var finishReason = GetFinishReason(response);
        ValidateToolResponse(result, chatRequest, requestId, finishReason);
        return result with { FinishReason = finishReason };
    }

    private static string? GetFinishReason(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("x-openconnect-finish-reason", out var values))
            return null;
        var reasons = values.ToArray();
        return reasons.Length == 1 && reasons[0] is "stop" or "length" or "tool_calls"
            ? reasons[0] : throw new InvalidDataException("Invalid inference finish reason.");
    }

    private static void ValidateToolResponse(CloudChatResponse response, CloudChatRequest request, string requestId, string? finishReason)
    {
        if (!string.Equals(response.SchemaVersion, "openconnect.cloud.inference.result/v1", StringComparison.Ordinal) ||
            !string.Equals(response.RequestId, requestId, StringComparison.Ordinal) ||
            !string.Equals(response.ModelId, request.ModelId, StringComparison.Ordinal))
            throw new InvalidDataException("Inference response does not match the active request.");
        if (response.Output is null || response.Usage is null || response.Usage.InputTokens < 0 ||
            response.Usage.OutputTokens < 0 || response.Usage.OutputTokens > request.Input.MaxTokens)
            throw new InvalidDataException("Inference response contains invalid output or token usage.");
        if (response.ToolCalls is null)
        {
            if (finishReason == "tool_calls")
                throw new InvalidDataException("Inference response has no tool calls.");
            return;
        }
        var offeredTools = request.Input.Tools;
        if (finishReason != "tool_calls" || offeredTools is null || request.Input.ToolChoice == "none" ||
            response.ToolCalls.Count is < 1 or > 64)
            throw new InvalidDataException("Inference response contains unexpected tool calls.");
        var names = new HashSet<string>(offeredTools.Where(t => t?.Function?.Name is not null).Select(t => t.Function.Name), StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var call in response.ToolCalls)
        {
            if (call is null || call.Type != "function" || call.Id is null || call.Id.Length is < 1 or > 256 ||
                call.Id.Any(c => c < '!' || c > '~') || !ids.Add(call.Id) || call.Function is null ||
                call.Function.Name is null || !names.Contains(call.Function.Name) || call.Function.Arguments is null ||
                Encoding.UTF8.GetByteCount(call.Function.Arguments) > 32768)
                throw new InvalidDataException("Inference response contains an invalid tool call.");
            try
            {
                using var document = JsonDocument.Parse(call.Function.Arguments, new JsonDocumentOptions { MaxDepth = 16 });
                if (document.RootElement.ValueKind != JsonValueKind.Object || !HasUniqueJsonNames(document.RootElement))
                    throw new InvalidDataException("Inference response contains invalid tool arguments.");
            }
            catch (JsonException exception) { throw new InvalidDataException("Inference response contains invalid tool arguments.", exception); }
        }
    }

    private static bool HasUniqueJsonNames(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
                if (!names.Add(property.Name) || !HasUniqueJsonNames(property.Value))
                    return false;
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                if (!HasUniqueJsonNames(item))
                    return false;
        }
        return true;
    }

    private async Task<T> SendPostAsync<T>(string relativePath, string capability, object payload, int maxResponseBytes, CancellationToken cancellationToken)
    {
        await RequireEgressApprovalAsync(capability, cancellationToken).ConfigureAwait(false);
        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        using var request = await CreateRequestAsync(HttpMethod.Post, relativePath, cancellationToken).ConfigureAwait(false);
        request.Content = new ByteArrayContent(jsonBytes);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json")
        {
            CharSet = Encoding.UTF8.WebName,
        };

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        return await ReadJsonAsync<T>(response.Content, maxResponseBytes, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<HttpRequestMessage> CreateRequestAsync(HttpMethod method, string relativePath, CancellationToken cancellationToken)
    {
        string? workloadToken = null;
        if (_options.Authentication == CloudAuthenticationMode.WorkloadCredential)
        {
            workloadToken = await ResolveWorkloadTokenAsync(cancellationToken).ConfigureAwait(false);
        }

        var requestUri = _httpClient.BaseAddress is not null
            ? new Uri(relativePath, UriKind.Relative)
            : new Uri(new Uri(_options.Endpoint!.AbsoluteUri.TrimEnd('/') + "/", UriKind.Absolute), relativePath);

        var request = new HttpRequestMessage(method, requestUri);
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (_options.Authentication == CloudAuthenticationMode.ApiKey && !string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);
        }
        else if (workloadToken is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", workloadToken);
        }

        request.Headers.TryAddWithoutValidation("traceparent", ResolveTraceparent());
        return request;
    }

    private async ValueTask<string> ResolveWorkloadTokenAsync(CancellationToken cancellationToken)
    {
        string? token;
        try
        {
            token = await _credentialProvider!.GetTokenAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            throw new OpenConnectCloudException(
                HttpStatusCode.Unauthorized,
                "credential_unavailable",
                "The OpenConnect Cloud workload credential could not be obtained");
        }

        if (!OpenConnectCloudOptions.IsValidCredential(token))
        {
            throw new OpenConnectCloudException(
                HttpStatusCode.Unauthorized,
                "credential_invalid",
                "The OpenConnect Cloud workload credential format is invalid");
        }

        return token!;
    }

    private static string ResolveTraceparent()
    {
        var current = Activity.Current;
        if (current is not null
            && current.IdFormat == ActivityIdFormat.W3C
            && !string.IsNullOrWhiteSpace(current.Id)
            && W3CTraceparentPattern.IsMatch(current.Id))
        {
            return current.Id;
        }

        var traceId = ActivityTraceId.CreateRandom().ToHexString();
        var spanId = ActivitySpanId.CreateRandom().ToHexString();
        return $"00-{traceId}-{spanId}-01";
    }

    private static string ResolveRequestId(string? requestId)
    {
        if (string.IsNullOrWhiteSpace(requestId))
        {
            return Guid.NewGuid().ToString("D");
        }

        if (!Guid.TryParse(requestId, out var parsed) || parsed == Guid.Empty)
        {
            throw new ArgumentException("RequestId must be a non-empty UUID.", nameof(requestId));
        }

        return parsed.ToString("D");
    }

    private string FormatExpiresAt(DateTimeOffset? expiresAtUtc)
    {
        var now = DateTimeOffset.UtcNow;
        var effective = expiresAtUtc?.ToUniversalTime() ?? now.Add(_options.RequestTimeout);
        if (effective <= now)
        {
            throw new ArgumentOutOfRangeException(nameof(expiresAtUtc), "ExpiresAtUtc must be in the future.");
        }

        if (effective - now > MaxEnvelopeDeadline)
        {
            effective = now.Add(MaxEnvelopeDeadline);
        }

        return effective.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var headerTraceId = GetHeaderValue(response, "x-trace-id");
        CloudProblemDetails? problem = null;

        var mediaType = response.Content.Headers.ContentType?.MediaType;
        var isJsonLike = string.Equals(mediaType, "application/problem+json", StringComparison.OrdinalIgnoreCase)
            || string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase);

        if (isJsonLike)
        {
            try
            {
                var bytes = await ReadBoundedBytesAsync(response.Content, MaxProblemResponseBytes, cancellationToken).ConfigureAwait(false);
                if (bytes.Length > 0)
                {
                    problem = JsonSerializer.Deserialize<CloudProblemDetails>(bytes, JsonOptions);
                }
            }
            catch (JsonException)
            {
                problem = null;
            }
            catch (InvalidDataException)
            {
                problem = null;
            }
        }

        var code = !string.IsNullOrWhiteSpace(problem?.Code)
            ? problem.Code
            : MapFallbackCode(response.StatusCode);
        var title = !string.IsNullOrWhiteSpace(problem?.Title)
            ? problem.Title
            : MapFallbackTitle(response.StatusCode);
        var traceId = !string.IsNullOrWhiteSpace(problem?.TraceId)
            ? problem.TraceId
            : headerTraceId;
        var retryable = problem?.Retryable ?? false;
        var detail = SanitizeOptionalDetail(problem?.Detail);

        throw new OpenConnectCloudException(
            response.StatusCode,
            code,
            title,
            traceId,
            retryable,
            detail,
            problem);
    }

    private static async Task<T> ReadJsonAsync<T>(HttpContent content, int maxBytes, CancellationToken cancellationToken)
    {
        var bytes = await ReadBoundedBytesAsync(content, maxBytes, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(bytes, JsonOptions)
            ?? throw new InvalidDataException("The OpenConnect Cloud service returned an empty JSON response.");
    }

    private static async Task<byte[]> ReadBoundedBytesAsync(HttpContent content, int maxBytes, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is long contentLength && contentLength > maxBytes)
        {
            throw new InvalidDataException($"The OpenConnect Cloud response exceeded the maximum allowed size of {maxBytes} bytes.");
        }

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[Math.Min(16_384, maxBytes)];
        var total = 0;

        while (true)
        {
            var read = await stream.ReadAsync(chunk.AsMemory(0, chunk.Length), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > maxBytes)
            {
                throw new InvalidDataException($"The OpenConnect Cloud response exceeded the maximum allowed size of {maxBytes} bytes.");
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static CloudCapabilitiesResult ParseCapabilitiesResult(byte[] payload, string? headerTraceId)
    {
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("The OpenConnect Cloud capabilities response must be a JSON object.");
        }

        var traceId = root.TryGetProperty("traceId", out var traceIdElement) && traceIdElement.ValueKind == JsonValueKind.String
            ? traceIdElement.GetString()
            : headerTraceId;

        var items = new List<CloudCapabilityDescriptor>();
        if (root.TryGetProperty("capabilities", out var capsElement))
        {
            if (capsElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in capsElement.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var capabilityName = TryGetString(entry, "id") ?? TryGetString(entry, "capability") ?? TryGetString(entry, "name");
                    if (string.IsNullOrWhiteSpace(capabilityName))
                    {
                        continue;
                    }

                    var status = TryGetString(entry, "status") ?? "unavailable";
                    var streaming = entry.TryGetProperty("streamingSupported", out var streamEl)
                        && streamEl.ValueKind == JsonValueKind.True;
                    items.Add(new CloudCapabilityDescriptor(capabilityName, status, streaming));
                }
            }
            else if (capsElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in capsElement.EnumerateObject())
                {
                    if (property.Value.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var status = TryGetString(property.Value, "status") ?? "unavailable";
                    var streaming = property.Value.TryGetProperty("streamingSupported", out var streamEl)
                        && streamEl.ValueKind == JsonValueKind.True;
                    items.Add(new CloudCapabilityDescriptor(property.Name, status, streaming));
                }
            }
        }

        return new CloudCapabilitiesResult(items, traceId);
    }

    private static string? TryGetString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static string? GetHeaderValue(HttpResponseMessage response, string headerName) =>
        response.Headers.TryGetValues(headerName, out var values) ? values.FirstOrDefault() : null;

    private static string? SanitizeOptionalDetail(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
        {
            return null;
        }

        return detail.Length <= MaxDetailLength ? detail : detail[..MaxDetailLength];
    }

    private static string MapFallbackCode(HttpStatusCode statusCode) => statusCode switch
    {
        HttpStatusCode.Unauthorized => "unauthorized",
        HttpStatusCode.Forbidden => "forbidden",
        HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity or HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.UnsupportedMediaType => "invalid_request",
        HttpStatusCode.Conflict => "conflict",
        HttpStatusCode.TooManyRequests => "rate_limited",
        HttpStatusCode.GatewayTimeout => "upstream_timeout",
        _ => "capability_unavailable",
    };

    private static string MapFallbackTitle(HttpStatusCode statusCode) => statusCode switch
    {
        HttpStatusCode.Unauthorized => "Authentication required",
        HttpStatusCode.Forbidden => "Access denied",
        HttpStatusCode.BadRequest => "Invalid request",
        HttpStatusCode.Conflict => "Request conflict",
        HttpStatusCode.TooManyRequests => "Rate limit exceeded",
        HttpStatusCode.GatewayTimeout => "Request deadline exceeded",
        _ => "Cloud capability unavailable",
    };
}
