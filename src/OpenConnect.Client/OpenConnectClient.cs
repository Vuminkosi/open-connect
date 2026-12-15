using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Serialization;
namespace OpenConnect.Client;

public sealed partial class OpenConnectClient : IOpenConnectClient
{
    private const int MaxBearerTokenLength = 8192;
    private static readonly ActivitySource ActivitySource = new("OpenConnect.Client");
    private static readonly JsonSerializerOptions JsonOptions = OpenConnectHttpJson.CreateOptions();
    private static readonly JsonSerializerOptions EventJsonOptions = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _httpClient;
    private readonly OpenConnectClientOptions? _options;

    public OpenConnectClient(HttpClient httpClient, IOptions<OpenConnectClientOptions>? options = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _options = options?.Value;
    }

    public async Task<TaskRecord> CreateTaskAsync(CreateTaskRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ClientTaskId) || request.ClientTaskId.Length > 128)
            throw new ArgumentException("A client task ID of 1 to 128 characters is required.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.IdempotencyKey) || request.IdempotencyKey.Length > 256)
            throw new ArgumentException("An idempotency key of 1 to 256 characters is required.", nameof(request));
        using var activity = ActivitySource.StartActivity("openconnect.task.create", ActivityKind.Client);
        using var message = new HttpRequestMessage(HttpMethod.Post, "tasks") { Content = JsonContent.Create(new { clientTaskId = request.ClientTaskId, message = request.Message, sessionId = request.SessionId }, options: JsonOptions) };
        message.Headers.TryAddWithoutValidation("Idempotency-Key", request.IdempotencyKey);
        using var response = await SendHttpAsync(message, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        return await ReadAsync<TaskRecord>(response, cancellationToken).ConfigureAwait(false);
    }
    public async Task<TaskRecord> CreateMiniComposerTaskAsync(CreateTaskRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ClientTaskId) || request.ClientTaskId.Length > 128)
            throw new ArgumentException("A client task ID of 1 to 128 characters is required.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.IdempotencyKey) || request.IdempotencyKey.Length > 256)
            throw new ArgumentException("An idempotency key of 1 to 256 characters is required.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.SessionId))
            throw new ArgumentException("An existing session ID is required for MiniComposer task submission.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.ClientConnectionId))
            throw new ArgumentException("An active client connection is required for MiniComposer task submission.", nameof(request));
        using var activity = ActivitySource.StartActivity("openconnect.task.create", ActivityKind.Client);
        using var message = new HttpRequestMessage(HttpMethod.Post, "minicomposer/tasks")
        {
            Content = JsonContent.Create(new { clientTaskId = request.ClientTaskId, message = request.Message, sessionId = request.SessionId, clientConnectionId = request.ClientConnectionId }, options: JsonOptions)
        };
        message.Headers.TryAddWithoutValidation("Idempotency-Key", request.IdempotencyKey);
        using var response = await SendHttpAsync(message, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        return await ReadAsync<TaskRecord>(response, cancellationToken).ConfigureAwait(false);
    }
    public Task<TaskRecord> CancelTaskAsync(TaskId taskId, CancellationToken cancellationToken = default) => SendAsync<TaskRecord>(HttpMethod.Post, $"tasks/{taskId.Value}/cancel", cancellationToken);
    public Task<TaskRecord> GetTaskAsync(TaskId taskId, CancellationToken cancellationToken = default) => SendAsync<TaskRecord>(HttpMethod.Get, $"tasks/{taskId.Value}", cancellationToken);
    public async Task<SessionRecord> CreateSessionAsync(CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "sessions")
        {
            Content = JsonContent.Create(new { name = "OpenConnect composer" }, options: JsonOptions)
        };
        using var response = await SendHttpAsync(request, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        return await ReadAsync<SessionRecord>(response, cancellationToken).ConfigureAwait(false);
    }

    public Task<SessionRecord> GetSessionAsync(SessionId sessionId, CancellationToken cancellationToken = default) => SendAsync<SessionRecord>(HttpMethod.Get, $"sessions/{sessionId.Value}", cancellationToken);
    public async Task PostClientInteractionResponseAsync(SessionId sessionId, ClientInteractionResponse response, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (string.IsNullOrWhiteSpace(response.CorrelationId) || response.CorrelationId.Length > 64)
            throw new ArgumentException("A bounded interaction correlation ID is required.", nameof(response));
        if (response.ResultKind is not ("page" or "plan" or "action"))
            throw new ArgumentException("The interaction result kind is unsupported.", nameof(response));
        if (string.IsNullOrWhiteSpace(response.PayloadJson) || response.PayloadJson.Length > 65_536)
            throw new ArgumentException("The interaction result payload must contain 1 to 65536 characters.", nameof(response));

        using var request = new HttpRequestMessage(HttpMethod.Post, $"sessions/{sessionId.Value}/liveui/responses")
        {
            Content = JsonContent.Create(response, options: JsonOptions)
        };
        using var httpResponse = await SendHttpAsync(request, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(httpResponse, cancellationToken).ConfigureAwait(false);
    }
    public async Task<IReadOnlyList<CapabilityDescriptor>> GetCapabilitiesAsync(CancellationToken cancellationToken = default) => await SendAsync<List<CapabilityDescriptor>>(HttpMethod.Get, "capabilities", cancellationToken).ConfigureAwait(false);

    /// <summary>Gets ready, non-expired host capabilities across all registry kinds.</summary>
    public async Task<IReadOnlyList<CapabilityDescriptor>> GetReadyCapabilitiesAsync(CancellationToken cancellationToken = default) =>
        await SendAsync<List<CapabilityDescriptor>>(HttpMethod.Get, "capabilities/ready", cancellationToken).ConfigureAwait(false);
    public async Task<SpeechSynthesisResult> SynthesizeSpeechAsync(SpeechSynthesisRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Text) || request.Text.Length > 2000)
            throw new ArgumentException("Speech text must contain 1-2000 characters.", nameof(request));
        using var message = new HttpRequestMessage(HttpMethod.Post, "speech/synthesize")
        {
            Content = JsonContent.Create(request, options: JsonOptions)
        };
        using var response = await SendHttpAsync(message, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        return await ReadAsync<SpeechSynthesisResult>(response, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Retrieves one finite snapshot of events available after the specified sequence.
    /// This method does not poll or reconnect; call it again with the last received event's
    /// sequence as the cursor to retrieve subsequent events.
    /// </summary>
    /// <param name="sessionId">The session whose events are retrieved.</param>
    /// <param name="afterSequence">The exclusive sequence cursor; defaults to zero.</param>
    /// <param name="cancellationToken">A token used to cancel the request or enumeration.</param>
    /// <returns>The events available after the cursor at the time of the request.</returns>
    public async IAsyncEnumerable<EventRecord> SubscribeEventsAsync(SessionId sessionId, long afterSequence = 0, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (afterSequence < 0)
            throw new ArgumentOutOfRangeException(nameof(afterSequence));
        using var activity = ActivitySource.StartActivity("openconnect.events.subscribe", ActivityKind.Client);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"sessions/{sessionId.Value}/events?after={afterSequence.ToString(CultureInfo.InvariantCulture)}");
        using var response = await SendHttpAsync(request, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        var events = await response.Content.ReadFromJsonAsync<List<EventRecord>>(JsonOptions, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("The OpenConnect service returned an empty response.");
        foreach (var item in events)
        { cancellationToken.ThrowIfCancellationRequested(); yield return item; }
    }

    /// <summary>
    /// Replays canonical event envelopes for a public session UUID after the specified sequence.
    /// This method performs one finite request; to resume, call it again with the last received
    /// event's sequence as the cursor. The cursor is exclusive: the server returns only events
    /// with a greater sequence, in ascending order.
    /// </summary>
    /// <param name="sessionId">The public session UUID from the canonical route (never derived from a ULID).</param>
    /// <param name="afterSequence">The exclusive sequence cursor; defaults to zero.</param>
    /// <param name="cancellationToken">A token used to cancel the request or enumeration.</param>
    /// <returns>The canonical envelopes available after the cursor at the time of the request.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="sessionId"/> is empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="afterSequence"/> is negative.</exception>
    /// <exception cref="OpenConnectClientException">
    /// Thrown when the service answers with a failure status. Status 422 with error code
    /// <c>legacy_event_without_identity</c> means a stored event lacks genuine canonical
    /// identity and cannot be projected; the caller must not silently skip it.
    /// </exception>
    public async IAsyncEnumerable<CanonicalAgentEvent> ReplayEventsAsync(Guid sessionId, long afterSequence = 0, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (sessionId == Guid.Empty)
            throw new ArgumentException("A non-empty session id is required.", nameof(sessionId));
        if (afterSequence < 0)
            throw new ArgumentOutOfRangeException(nameof(afterSequence));
        using var activity = ActivitySource.StartActivity("openconnect.events.replay", ActivityKind.Client);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"sessions/{sessionId:D}/events?afterSequence={afterSequence.ToString(CultureInfo.InvariantCulture)}");
        using var response = await SendHttpAsync(request, cancellationToken).ConfigureAwait(false);
        if ((int)response.StatusCode == 422)
        {
            var code = await ReadUnprocessableCodeAsync(response, cancellationToken).ConfigureAwait(false);
            throw new OpenConnectClientException(422, code, "A stored session event lacks genuine canonical identity and cannot be projected as a canonical envelope.");
        }
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        var events = await response.Content.ReadFromJsonAsync<List<CanonicalAgentEvent>>(EventJsonOptions, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("The OpenConnect service returned an empty response.");
        foreach (var item in events)
        { cancellationToken.ThrowIfCancellationRequested(); yield return item; }
    }
    private static async Task<string> ReadUnprocessableCodeAsync(HttpResponseMessage response, CancellationToken token)
    {
        const string legacyCode = "legacy_event_without_identity";
        try
        {
            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false), cancellationToken: token).ConfigureAwait(false);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("type", out var value) &&
                value.ValueKind == JsonValueKind.String &&
                (value.GetString() ?? string.Empty).Contains("legacy-event-without-canonical-identity", StringComparison.Ordinal))
                return legacyCode;
        }
        catch (JsonException) { }
        return "unprocessable_entity";
    }
    private async Task<T> SendAsync<T>(HttpMethod method, string path, CancellationToken cancellationToken)
    {
        using var activity = ActivitySource.StartActivity("openconnect.http", ActivityKind.Client);
        using var request = new HttpRequestMessage(method, path);
        using var response = await SendHttpAsync(request, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        return await ReadAsync<T>(response, cancellationToken).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendHttpAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await ApplyAuthenticationAsync(request, cancellationToken).ConfigureAwait(false);
        return await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask ApplyAuthenticationAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (_options is null)
            return;

        switch (_options.Authentication)
        {
            case ClientAuthenticationMode.BearerToken:
                var allowedOrigin = _options.ApiBaseAddress ?? _httpClient.BaseAddress;
                var resolvedUri = ResolveRequestUri(request.RequestUri, _httpClient.BaseAddress ?? _options.ApiBaseAddress);
                if (allowedOrigin is not null && resolvedUri is not null && IsSameOrigin(resolvedUri, allowedOrigin))
                {
                    var token = await ResolveBearerTokenAsync(cancellationToken).ConfigureAwait(false);
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                }
                break;

            case ClientAuthenticationMode.None:
                request.Headers.Authorization = null;
                break;

            case ClientAuthenticationMode.Cookie:
            case ClientAuthenticationMode.Host:
            default:
                break;
        }
    }

    private async ValueTask<string> ResolveBearerTokenAsync(CancellationToken cancellationToken)
    {
        var provider = _options?.AccessTokenProvider
            ?? throw new InvalidOperationException("BearerToken authentication requires an AccessTokenProvider.");
        var token = await provider(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(token) || token.Length > MaxBearerTokenLength)
            throw new InvalidOperationException("The configured access token provider returned an invalid bearer token.");

        for (var i = 0; i < token.Length; i++)
        {
            var ch = token[i];
            if (char.IsWhiteSpace(ch) || char.IsControl(ch))
                throw new InvalidOperationException("The configured access token provider returned an invalid bearer token.");
        }

        return token;
    }

    private static Uri? ResolveRequestUri(Uri? requestUri, Uri? baseAddress)
    {
        if (requestUri is null)
            return baseAddress;
        if (requestUri.IsAbsoluteUri)
            return requestUri;
        return baseAddress is not null ? new Uri(baseAddress, requestUri) : null;
    }

    private static bool IsSameOrigin(Uri candidate, Uri allowed) =>
        string.Equals(candidate.Host, allowed.Host, StringComparison.OrdinalIgnoreCase)
        && GetEffectivePort(candidate) == GetEffectivePort(allowed)
        && IsSecureScheme(candidate.Scheme) == IsSecureScheme(allowed.Scheme);

    private static int GetEffectivePort(Uri uri) =>
        !uri.IsDefaultPort
            ? uri.Port
            : uri.Scheme.ToLowerInvariant() switch
            {
                "https" or "wss" => 443,
                "http" or "ws" => 80,
                _ => uri.Port
            };

    private static bool IsSecureScheme(string scheme) =>
        string.Equals(scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
        || string.Equals(scheme, "wss", StringComparison.OrdinalIgnoreCase);

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken token) => await response.Content.ReadFromJsonAsync<T>(JsonOptions, token).ConfigureAwait(false) ?? throw new InvalidDataException("The OpenConnect service returned an empty response.");
    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken token)
    {
        if (response.IsSuccessStatusCode)
            return;
        string? code = null;
        const string message = "The OpenConnect service could not complete the request.";
        try
        {
            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false), cancellationToken: token).ConfigureAwait(false);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                code = ReadString(doc.RootElement, "code") is { } bodyCode && IsIdentifier(bodyCode)
                    ? bodyCode
                    : CodeFromProblemType(ReadString(doc.RootElement, "type"));
            }
        }
        catch (JsonException) { }
        throw new OpenConnectClientException((int)response.StatusCode, code, message);
    }
    private static string? ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static bool IsIdentifier(string candidate) =>
        candidate is { Length: > 0 and <= 64 } && candidate.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-');
    private static string RawPath(string type)
    {
        var start = type.IndexOf("://", StringComparison.Ordinal) + 3;
        var slash = type.IndexOf('/', start);
        return slash < 0 ? string.Empty : type[slash..];
    }
    // Hosts send RFC 9457 `type` as an absolute https URI such as
    // https://openconnect.dev/problems/idempotency-conflict; the last path segment is the code.
    private static string? CodeFromProblemType(string? type)
    {
        if (type is not null && IsIdentifier(type))
            return type;
        if (type is not { Length: > 0 and <= 256 } || type.Any(character => char.IsControl(character) || char.IsWhiteSpace(character)))
            return null;
        if (!Uri.TryCreate(type, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            return null;
        // System.Uri normalizes dot segments and percent-escapes, so validate the raw path instead.
        var rawPath = RawPath(type);
        if (rawPath.Contains('%'))
            return null;
        var segments = rawPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(part => part is "." or ".."))
            return null;
        var segment = segments.LastOrDefault();
        return segment is not null && IsIdentifier(segment) ? segment : null;
    }
}
