using System.Collections.Concurrent;
using System.Data.Common;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Persistence;
using OpenConnect.Abstractions.Serialization;
using OpenConnect.Core;
using OpenConnect.Hosting.AspNetCore.Execution;
using OpenConnect.Privacy;

[assembly: InternalsVisibleTo("OpenConnect.Hosting.Tests")]

namespace OpenConnect.Hosting.AspNetCore;

/// <summary>Maps the versioned OpenConnect HTTP API.</summary>
public static class EndpointRouteBuilderExtensions
{
    private static readonly ConditionalWeakTable<IEndpointRouteBuilder, HashSet<string>> MappedEndpointGroups = new();
    private static readonly ConditionalWeakTable<InMemorySessionStore, Streaming.SessionEventTicketStore> SessionEventTicketStores = new();
    private static readonly JsonSerializerOptions JsonOptions = OpenConnectHttpJson.CreateOptions();

    private static bool TryMarkMapped(IEndpointRouteBuilder endpoints, string groupName)
    {
        var set = MappedEndpointGroups.GetOrCreateValue(endpoints);
        lock (set)
        {
            return set.Add(groupName);
        }
    }

    /// <summary>Maps OpenConnect endpoints under <c>/openconnect/v1</c>.</summary>
    public static IEndpointRouteBuilder MapOpenConnect(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        if (TryMarkMapped(endpoints, "core"))
        {
            var group = endpoints.MapGroup("/openconnect/v1");

            group.MapPost("/tasks", async (HttpContext context, TaskRequest request, CancellationToken cancellationToken) =>
            {
                var store = context.RequestServices.GetService<InMemoryTaskStore>();
                return store is null
                    ? CodedProblem(StatusCodes.Status503ServiceUnavailable, "capability_unavailable", "Task execution is not configured. Register bounded task execution to enable task submission.")
                    : await HandleCreateTaskAsync(context, request, store, cancellationToken);
            }).RequireAuthorization();
            group.MapPost("/minicomposer/tasks", async (HttpContext context, TaskRequest request, CancellationToken cancellationToken) =>
            {
                var store = context.RequestServices.GetService<InMemoryTaskStore>();
                return store is null
                    ? CodedProblem(StatusCodes.Status503ServiceUnavailable, "capability_unavailable", "Task execution is not configured.")
                    : await HandleCreateTaskAsync(context, request, store, cancellationToken, HostTaskOrigin.MiniComposer);
            }).RequireAuthorization();
            group.MapGet("/tasks/{id}", HandleGetTaskAsync).RequireAuthorization();
            group.MapPost("/tasks/{id}/cancel", HandleCancelTaskAsync).RequireAuthorization();
            group.MapGet("/tasks/{id}/tools/{invocationId}", (string id, string invocationId, HttpContext context, IServiceProvider services) =>
            {
                var tracker = services.GetService<DurableToolExecutionTracker>();
                return tracker is null ? CodedProblem(StatusCodes.Status503ServiceUnavailable, "capability_unavailable", "Tool tracking is not configured.") : HandleGetToolInvocationStatus(id, invocationId, context, tracker);
            }).RequireAuthorization();
            group.MapPost("/sessions", HandleCreateSessionAsync).RequireAuthorization();
            group.MapGet("/sessions/{id}", HandleGetSessionAsync).RequireAuthorization();
            group.MapGet("/sessions/{id}/events", HandleGetSessionEventsFromRequestAsync).RequireAuthorization();
            group.MapPost("/sessions/{id}/events/ticket", HandleCreateSessionEventTicketAsync).RequireAuthorization();
            group.Map("/sessions/{id}/events/stream", HandleStreamSessionEventsAsync);
            group.MapPost("/sessions/{id}/liveui/responses", HandlePostClientInteractionResponseAsync).RequireAuthorization();
            group.MapGet("/capabilities", HandleCapabilities).RequireAuthorization();
            group.MapGet("/capabilities/ready", HandleReadyCapabilities).RequireAuthorization();
            group.MapPost("/speech/synthesize", async (HttpContext context, SpeechRequest request, CancellationToken cancellationToken) =>
            {
                var httpClientFactory = context.RequestServices.GetService<IHttpClientFactory>();
                return httpClientFactory is null
                    ? Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Speech synthesis is not configured.")
                    : await HandleSpeechSynthesisAsync(request, context.RequestServices.GetRequiredService<IConfiguration>(), httpClientFactory, context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("OpenConnect.Speech"), cancellationToken);
            }).RequireAuthorization();
            group.MapGet("/components", HandleComponents).RequireAuthorization();
            group.MapGet("/health", () => Results.Ok(new { status = "healthy" }));
            group.MapGet("/health/ready", HandleReady).RequireAuthorization();
        }

        // Sub-feature endpoints are idempotent and safe to map here or call explicitly
        endpoints.MapOpenConnectVoice();
        endpoints.MapOpenConnectNavigator();
        endpoints.MapOpenConnectMcp();
        endpoints.MapOpenConnectMessaging();

        return endpoints;
    }

    /// <summary>Maps OpenConnect voice endpoints under <c>/openconnect/v1/voice</c>.</summary>
    public static IEndpointRouteBuilder MapOpenConnectVoice(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        if (!TryMarkMapped(endpoints, "voice"))
            return endpoints;

        var group = endpoints.MapGroup("/openconnect/v1/voice");
        group.MapGet("/status", (IServiceProvider services) =>
        {
            var vad = services.GetService<ServerSileroVadEngine>();
            var onnxVad = services.GetService<OpenConnect.Abstractions.Speech.IVoiceActivityDetector>();
            return Results.Ok(new { vadConfigured = vad is not null || onnxVad is not null });
        }).RequireAuthorization();

        group.MapPost("/audio", async (HttpContext context, CancellationToken cancellationToken) =>
        {
            const long maxAudioBytes = 10 * 1024 * 1024;
            var isAudio = context.Request.ContentType is { Length: > 0 } contentType &&
                contentType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase);
            if (!context.Request.HasFormContentType && !isAudio)
            {
                return Results.Problem(statusCode: StatusCodes.Status415UnsupportedMediaType, title: "Audio payload must be audio/* or multipart form.");
            }
            if (context.Request.ContentLength is { } contentLength && contentLength > maxAudioBytes)
            {
                return Results.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: "Audio payload exceeds maximum allowed size.");
            }
            if (context.Request.ContentLength is null && context.Request.Body is { CanRead: true } body)
            {
                var buffer = new byte[16 * 1024];
                long totalRead = 0;
                while (true)
                {
                    var read = await body.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                        break;
                    totalRead += read;
                    if (totalRead > maxAudioBytes)
                    {
                        return Results.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: "Audio payload exceeds maximum allowed size.");
                    }
                }
            }
            return Results.Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Recorded audio upload transcription is unavailable.",
                detail: "Direct /openconnect/v1/voice/audio upload processing is not enabled on this host; use the authenticated realtime voice WebSocket endpoint.",
                extensions: new Dictionary<string, object?> { ["code"] = ErrorCodes.CapabilityUnavailable });
        }).RequireAuthorization();

        group.Map("/realtime/{sessionId}", async (HttpContext context, string sessionId, CancellationToken cancellationToken) =>
        {
            await VoiceRealtimeWebSocketHandler.HandleAsync(context, sessionId, cancellationToken).ConfigureAwait(false);
        }).RequireAuthorization();

        return endpoints;
    }

    /// <summary>Maps OpenConnect navigator endpoints under <c>/openconnect/v1/navigator</c>.</summary>
    public static IEndpointRouteBuilder MapOpenConnectNavigator(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        if (!TryMarkMapped(endpoints, "navigator"))
            return endpoints;

        var group = endpoints.MapGroup("/openconnect/v1/navigator");
        group.MapGet("/status", (IServiceProvider services) =>
        {
            var registry = services.GetService<IWorkerCapabilityRegistry>();
            var ready = registry?.GetReady().Where(w => w.Kind == OpenConnectWorkerKind.NavigatorPlaywright).ToArray() ?? [];
            return Results.Ok(new { ready = ready.Length > 0, count = ready.Length });
        }).RequireAuthorization();

        return endpoints;
    }

    /// <summary>Maps OpenConnect MCP endpoints under <c>/openconnect/v1/mcp</c>.</summary>
    public static IEndpointRouteBuilder MapOpenConnectMcp(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        if (!TryMarkMapped(endpoints, "mcp"))
            return endpoints;

        var group = endpoints.MapGroup("/openconnect/v1/mcp");
        group.MapGet("/tools", (HttpContext context, string? agent, CancellationToken cancellationToken) =>
            HandleListMcpToolsAsync(context, agent, cancellationToken)).RequireAuthorization();

        return endpoints;
    }

    internal static async Task<IResult> HandleListMcpToolsAsync(HttpContext context, string? agent, CancellationToken cancellationToken)
    {
        var tenantClaim = context.User.FindFirstValue("tenant_id");
        var principalClaim = context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? context.User.FindFirstValue("sub");
        if (!UlidTryParse(tenantClaim, out var tenant) || !UlidTryParse(principalClaim, out var principal))
            return IdentityError();

        if (agent is not null && agent.Any(char.IsControl))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["agent"] = ["An agent ID of at most 128 printable characters is required."] });

        var agentValue = string.IsNullOrWhiteSpace(agent) ? "default" : agent.Trim();
        if (agentValue.Length > 128)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["agent"] = ["An agent ID of at most 128 printable characters is required."] });

        var services = context.RequestServices;
        var agentId = new AgentId(agentValue);
        var tenantId = new TenantId(tenant);
        var principalId = new PrincipalId(principal);
        if (services.GetService<IToolDiscovery>() is { } discovery)
            return Results.Ok(await discovery.DiscoverAsync(agentId, principalId, tenantId, new TaskId(default), cancellationToken).ConfigureAwait(false));

        // Fail closed: without policy-evaluated discovery only the catalog's own authorized view is returned.
        var catalog = services.GetService<IToolCatalog>();
        return Results.Ok(catalog is not null ? catalog.GetAuthorized(agentId, principalId, tenantId) : Array.Empty<ToolDescriptor>());
    }

    /// <summary>Maps OpenConnect IMessaging, agent discovery, and device enrollment endpoints idempotently under <c>/openconnect/v1</c>.</summary>
    public static IEndpointRouteBuilder MapOpenConnectMessaging(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        if (!TryMarkMapped(endpoints, "messaging"))
            return endpoints;

        Messaging.MessagingEndpoints.MapRoutes(endpoints);
        return endpoints;
    }

    private static async Task<IResult> HandleSpeechSynthesisAsync(
        SpeechRequest request,
        IConfiguration configuration,
        IHttpClientFactory httpClientFactory,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Text) || request.Text.Length > 2000 ||
            !string.Equals(request.VoiceId, "af_heart", StringComparison.Ordinal) ||
            request.Format is not ("pcm" or "wav"))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["speech"] = ["Only af_heart PCM or WAV synthesis is supported."] });

        var endpoint = configuration["Workers:Kokoro:Endpoint"];
        var token = configuration["OPENCONNECT_WORKER_TOKEN"];
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var workerUri) || string.IsNullOrWhiteSpace(token))
            return Results.Problem(statusCode: 503, title: "Kokoro speech worker is not configured.");

        using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(workerUri, "/internal/v1/execute"));
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        message.Content = JsonContent.Create(new
        {
            schemaVersion = "openconnect.v1",
            taskId = $"tts-{Guid.NewGuid():N}",
            kind = "speech.synthesize",
            payload = new
            {
                schemaVersion = "openconnect.v1",
                text = request.Text,
                voiceId = "af_heart",
                locale = request.Locale,
                format = request.Format,
                speechEpoch = request.SpeechEpoch,
                idempotencyKey = request.IdempotencyKey
            }
        });

        try
        {
            using var response = await httpClientFactory.CreateClient("openconnect-kokoro").SendAsync(message, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode switch { 503 => 503, 408 or 504 => 504, _ => 502 };
                logger.LogWarning("Speech worker returned HTTP status {WorkerStatus}; mapped to {GatewayStatus}.", (int)response.StatusCode, status);
                return Results.Problem(statusCode: status, title: "Kokoro speech synthesis failed.");
            }

            JsonDocument document;
            try
            {
                document = await JsonDocument.ParseAsync(
                    await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false),
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                logger.LogWarning("Speech worker returned invalid JSON.");
                return Results.Problem(statusCode: 502, title: "Kokoro returned an invalid synthesis response.");
            }

            using (document)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (document.RootElement.ValueKind != JsonValueKind.Object ||
                    !document.RootElement.TryGetProperty("result", out var result) ||
                    result.ValueKind != JsonValueKind.Object)
                    return Results.Problem(statusCode: 502, title: "Kokoro returned an invalid synthesis response.");
                return Results.Json(result.Clone());
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            logger.LogWarning("Speech worker timed out ({FailureType}).", ex.GetType().Name);
            return Results.Problem(statusCode: 504, title: "Kokoro speech synthesis timed out.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            // Transport implementations may wrap cancellation; caller abort still wins.
            cancellationToken.ThrowIfCancellationRequested();
            logger.LogWarning("Speech worker transport failed ({FailureType}).", ex.GetType().Name);
            return Results.Problem(statusCode: 502, title: "Kokoro speech worker could not be reached.");
        }
    }

    private sealed record SpeechRequest(string Text, string VoiceId = "af_heart", string Locale = "en-US", string Format = "pcm", long SpeechEpoch = 0, string? IdempotencyKey = null);

    internal static async Task<IResult> HandleCreateTaskAsync(HttpContext context, TaskRequest request, InMemoryTaskStore store, CancellationToken cancellationToken, HostTaskOrigin origin = HostTaskOrigin.NonInteractive)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.ClientTaskId) || request.ClientTaskId.Length > 128)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["clientTaskId"] = ["A client task ID of at most 128 characters is required."] });

        var key = context.Request.Headers["Idempotency-Key"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(key) || key.Length > 256)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["Idempotency-Key"] = ["A valid Idempotency-Key header is required."] });

        var tenantClaim = context.User.FindFirstValue("tenant_id");
        var principalClaim = context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? context.User.FindFirstValue("sub");
        if (!UlidTryParse(tenantClaim, out var tenant) || !UlidTryParse(principalClaim, out var principal))
            return IdentityError();

        if (request.Message?.Length > 32_000)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["message"] = ["A message of at most 32000 characters is allowed."] });
        if (request.SessionId is not null && !UlidTryParse(request.SessionId, out _))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["sessionId"] = ["A valid session ID is required."] });

        var services = context.RequestServices;
        if (services.GetService<IHostTaskExecutionDispatcher>() is not { } dispatcher ||
            services.GetService<IHostTaskExecutionAuthorizer>() is null || services.GetService<IHostTaskExecutor>() is null)
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Task execution is not configured. Register an executor and authorizer to enable task submission.");
        if (origin == HostTaskOrigin.MiniComposer && request.SessionId is null)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["sessionId"] = ["An existing session is required."] });
        if (origin == HostTaskOrigin.MiniComposer && string.IsNullOrWhiteSpace(request.ClientConnectionId))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["clientConnectionId"] = ["An active client connection is required."] });
        if (request.SessionId is not null)
        {
            var sessionId = Ulid.Parse(request.SessionId);
            var localSessions = services.GetService<InMemorySessionStore>();
            var durableSessions = services.GetService<ISessionStore>();
            if (localSessions is null)
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Session execution is unavailable.");
            if (durableSessions is not null)
            {
                OpenConnect.Abstractions.Persistence.SessionRecord? durable;
                try
                { durable = await durableSessions.GetAsync(new SessionId(sessionId), new TenantId(tenant), new PrincipalId(principal), cancellationToken).ConfigureAwait(false); }
                catch (Exception exception) when (cancellationToken.IsCancellationRequested && IsStorageUnavailable(exception))
                { throw new OperationCanceledException("Session lookup was canceled.", exception, cancellationToken); }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested && IsStorageUnavailable(exception))
                { return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Session persistence is unavailable."); }
                if (durable is null || durable.Id.Value != sessionId || durable.TenantId.Value != tenant || durable.PrincipalId.Value != principal)
                    return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Session not found.");
                if (!localSessions.TryRestore(durable))
                    return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Session execution is unavailable.");
            }
            else if (localSessions.Get(sessionId) is not { } session || session.TenantId.Value != tenant || session.PrincipalId.Value != principal)
                return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Session not found.");
        }
        using var presenceClaim = origin == HostTaskOrigin.MiniComposer
            ? services.GetService<InMemorySessionStore>()?.TryClaimSoleConnection(new SessionId(Ulid.Parse(request.SessionId!)))
            : null;
        if (origin == HostTaskOrigin.MiniComposer &&
            (presenceClaim is null || !string.Equals(presenceClaim.ConnectionId, request.ClientConnectionId, StringComparison.Ordinal)))
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Exactly one active session connection is required.", type: "https://openconnect.dev/problems/session-presence");
        // A reconnect may recover the same admitted task, but never changes the connection
        // captured in its existing execution record or grants access to its pending work.
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{(int)origin}\n{request.ClientTaskId}\n{request.Message}\n{request.SessionId}")));
        var boundRequest = request with
        {
            BoundConnectionId = presenceClaim?.ConnectionId,
            BoundAuthorization = HostTaskAuthorizationCapture.Capture(context.User, new TenantId(tenant), new PrincipalId(principal))
        };
        var result = await dispatcher.AcceptAsync(boundRequest, key, fingerprint, new TenantId(tenant), new PrincipalId(principal), cancellationToken, origin);
        return result.Status switch
        {
            ExecutionAdmissionStatus.Conflict => Results.Problem(statusCode: 409, title: "The idempotency key was already used with a different request.", type: "https://openconnect.dev/problems/idempotency-conflict"),
            ExecutionAdmissionStatus.Unavailable => Results.Problem(statusCode: 503, title: "Task execution is at capacity. Try again shortly."),
            _ => IdentifierJson(result.Task!, StatusCodes.Status202Accepted, $"/openconnect/v1/tasks/{result.Task!.Id.Value}")
        };
    }

    internal static async Task<IResult> HandleGetTaskAsync(string id, HttpContext context, InMemoryTaskStore store, CancellationToken cancellationToken)
    {
        if (!UlidTryParse(id, out var value))
            return Results.Problem(statusCode: 400, title: "The task ID is invalid.");
        if (!UlidTryParse(context.User.FindFirstValue("tenant_id"), out var tenant) ||
            !UlidTryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? context.User.FindFirstValue("sub"), out var principal))
            return IdentityError();
        var durable = context.RequestServices.GetService<ITaskStore>();
        OpenConnect.Abstractions.TaskRecord? task;
        try
        {
            task = durable is null
                ? await store.GetAsync(value, cancellationToken)
                : await durable.GetAsync(new TaskId(value), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (cancellationToken.IsCancellationRequested && IsStorageUnavailable(exception))
        {
            throw new OperationCanceledException("The status request was canceled.", exception, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && IsStorageUnavailable(exception))
        {
            return Results.Problem(statusCode: 503, title: "Task persistence is unavailable.");
        }
        return task is null || task.Id.Value != value || task.TenantId.Value != tenant || task.PrincipalId.Value != principal
            ? Results.Problem(statusCode: 404, title: "Task not found.")
            : IdentifierJson(task, StatusCodes.Status200OK);
    }

    internal static async Task<IResult> HandleCancelTaskAsync(string id, HttpContext context, InMemoryTaskStore store, CancellationToken cancellationToken)
    {
        if (!UlidTryParse(id, out var value))
            return Results.Problem(statusCode: 400, title: "The task ID is invalid.");
        if (!TryIdentity(context, out var tenant, out var principal))
            return IdentityError();
        var existing = await store.GetAsync(value, cancellationToken);
        if (existing is null || existing.TenantId.Value != tenant || existing.PrincipalId.Value != principal)
            return Results.Problem(statusCode: 404, title: "Task not found.");
        var dispatcher = context.RequestServices.GetService<IHostTaskExecutionDispatcher>();
        if (dispatcher is null)
            return Results.Problem(statusCode: 503, title: "Task execution is not configured.");
        var cancelled = await dispatcher.CancelAsync(value, cancellationToken);
        return cancelled is null ? Results.Json(null, options: OpenConnectHttpJson.CreateOptions()) : IdentifierJson(cancelled, StatusCodes.Status200OK);
    }

    internal static IResult HandleGetToolInvocationStatus(string id, string invocationId, HttpContext context, DurableToolExecutionTracker tracker)
    {
        if (!UlidTryParse(id, out var taskId) || !UlidTryParse(invocationId, out var invId))
            return Results.Problem(statusCode: 400, title: "The task or tool invocation ID is invalid.");

        if (!TryIdentity(context, out var tenant, out var principal))
            return IdentityError();

        var record = tracker.GetSanitized(invId, new TenantId(tenant), new PrincipalId(principal));
        if (record is null || record.TaskId.Value != taskId)
            return Results.Problem(statusCode: 404, title: "Tool invocation not found.");

        return IdentifierJson(record, StatusCodes.Status200OK);
    }

    internal static IResult HandleCreateSession(HttpContext context, SessionRequest? request, InMemorySessionStore store)
    {
        if (!TryIdentity(context, out var tenant, out var principal))
            return IdentityError();
        SessionRecord session;
        try
        {
            session = store.Create(new TenantId(tenant), new PrincipalId(principal));
        }
        catch (SessionLimitExceededException ex)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status429TooManyRequests,
                title: "Session limit exceeded.",
                detail: ex.Message,
                type: "https://openconnect.dev/problems/rate_limited");
        }
        return IdentifierJson(session, StatusCodes.Status201Created, $"/openconnect/v1/sessions/{session.Id.Value}");
    }

    /// <summary>Creates a session and registers its genuine public UUID in the durable mapping when available.</summary>
    /// <remarks>
    /// Wire-identical to <see cref="HandleCreateSession"/> (same 201 body/location). When durable
    /// session persistence is registered, the session and its freshly generated public UUID mapping
    /// are committed together. A mapping conflict fails closed; an absent durable store keeps local behavior.
    /// </remarks>
    internal static async Task<IResult> HandleCreateSessionAsync(HttpContext context, SessionRequest? request, InMemorySessionStore store, CancellationToken cancellationToken = default)
    {
        if (!TryIdentity(context, out var tenant, out var principal))
            return IdentityError();
        SessionRecord session;
        try
        {
            session = store.Create(new TenantId(tenant), new PrincipalId(principal));
        }
        catch (SessionLimitExceededException ex)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status429TooManyRequests,
                title: "Session limit exceeded.",
                detail: ex.Message,
                type: "https://openconnect.dev/problems/rate_limited");
        }

        var mapping = context.RequestServices.GetService<ISessionUuidMappingStore>();
        var durableSessions = context.RequestServices.GetService<ISessionStore>();
        var unitOfWork = context.RequestServices.GetService<IOpenConnectPersistenceUnitOfWork>();
        if (durableSessions is not null && (mapping is null || unitOfWork is null))
        {
            store.Remove(session.Id.Value);
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Session persistence is unavailable.");
        }
        if (mapping is not null)
        {
            var publicId = Guid.NewGuid();
            SessionUuidMappingSaveOutcome outcome;
            try
            {
                if (durableSessions is not null)
                {
                    outcome = await unitOfWork!.ExecuteAsync(async ct =>
                    {
                        var result = await mapping.TryAddAsync(publicId, session.Id, session.TenantId, session.PrincipalId, ct).ConfigureAwait(false);
                        if (result != SessionUuidMappingSaveOutcome.Conflict)
                            await durableSessions.UpsertAsync(new OpenConnect.Abstractions.Persistence.SessionRecord(
                                session.Id, session.TenantId, session.PrincipalId, 1)
                            { CreatedAt = session.CreatedAt }, ct).ConfigureAwait(false);
                        return result;
                    }, cancellationToken).ConfigureAwait(false);
                }
                else
                    outcome = await mapping.TryAddAsync(publicId, session.Id, session.TenantId, session.PrincipalId, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                store.Remove(session.Id.Value);
                throw;
            }

            if (outcome == SessionUuidMappingSaveOutcome.Conflict)
            {
                store.Remove(session.Id.Value);
                return Results.Problem(
                    statusCode: StatusCodes.Status409Conflict,
                    title: "Session could not be created due to a mapping conflict.",
                    type: "https://openconnect.dev/problems/session-mapping-conflict");
            }

            if (context.RequestServices.GetService<ISessionUuidResolver>() is InMemorySessionUuidResolver memory)
                memory.Register(publicId, session.Id.Value);
        }

        return IdentifierJson(session, StatusCodes.Status201Created, $"/openconnect/v1/sessions/{session.Id.Value}");
    }

    internal static IResult HandleGetSession(string id, HttpContext context, InMemorySessionStore store)
    {
        if (!UlidTryParse(id, out var value))
            return Results.Problem(statusCode: 400, title: "The session ID is invalid.");
        if (!TryIdentity(context, out var tenant, out var principal))
            return IdentityError();
        var session = store.Get(value);
        return session is null || session.TenantId.Value != tenant || session.PrincipalId.Value != principal
            ? Results.Problem(statusCode: 404, title: "Session not found.") : IdentifierJson(session, StatusCodes.Status200OK);
    }

    internal static async Task<IResult> HandleGetSessionAsync(string id, HttpContext context, InMemorySessionStore store, CancellationToken cancellationToken = default)
    {
        if (!UlidTryParse(id, out var value))
            return Results.Problem(statusCode: 400, title: "The session ID is invalid.");
        if (!TryIdentity(context, out var tenant, out var principal))
            return IdentityError();
        var durable = context.RequestServices.GetService<ISessionStore>();
        if (durable is null)
            return HandleGetSession(id, context, store);
        var sessionId = new SessionId(value);
        var tenantId = new TenantId(tenant);
        var principalId = new PrincipalId(principal);
        OpenConnect.Abstractions.Persistence.SessionRecord? session;
        try
        { session = await durable.GetAsync(sessionId, tenantId, principalId, cancellationToken).ConfigureAwait(false); }
        catch (Exception exception) when (cancellationToken.IsCancellationRequested && IsStorageUnavailable(exception))
        {
            throw new OperationCanceledException("The status request was canceled.", exception, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && IsStorageUnavailable(exception))
        {
            return Results.Problem(statusCode: 503, title: "Session persistence is unavailable.");
        }
        if (session is null || session.Id != sessionId || session.TenantId != tenantId || session.PrincipalId != principalId)
            return Results.Problem(statusCode: 404, title: "Session not found.");
        if (session.CreatedAt is not { } createdAt)
            return Results.Problem(statusCode: 503, title: "Session persistence is unavailable.");
        return IdentifierJson(new SessionRecord(sessionId, tenantId, principalId, createdAt), StatusCodes.Status200OK);
    }

    internal static async Task<IResult> HandlePostClientInteractionResponseAsync(
        string id,
        ClientInteractionResponse response,
        HttpContext context,
        InMemorySessionStore store,
        CancellationToken cancellationToken = default)
    {
        if (!UlidTryParse(id, out var value) ||
            !Guid.TryParseExact(response.CorrelationId, "D", out var correlationId) || correlationId == Guid.Empty ||
            response.ResultKind is not ("page" or "plan" or "action") ||
            string.IsNullOrWhiteSpace(response.PayloadJson) || response.PayloadJson.Length > 65_536)
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "The client interaction response is invalid.");
        try
        {
            using var payload = JsonDocument.Parse(response.PayloadJson);
            if (payload.RootElement.ValueKind != JsonValueKind.Object)
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "The client interaction response payload is invalid.");
        }
        catch (JsonException)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "The client interaction response payload is invalid.");
        }
        if (!TryIdentity(context, out var tenant, out var principal))
            return IdentityError();
        var session = store.Get(value);
        if (session is null || session.TenantId.Value != tenant || session.PrincipalId.Value != principal)
            return CodedProblem(StatusCodes.Status404NotFound, "session_not_found", "Session not found.");

        if (string.IsNullOrWhiteSpace(response.ConnectionId))
            return CodedProblem(StatusCodes.Status400BadRequest, "invalid_request", "The client interaction response is invalid.");
        if (response.ResultKind == "page")
        {
            var gate = context.RequestServices.GetService<IEgressGate>();
            var screen = await ClientPageEgressScreen.EvaluateAsync(response.PayloadJson, session, gate, cancellationToken)
                .ConfigureAwait(false);
            if (screen == ClientPageScreenResult.Unavailable)
                return CodedProblem(StatusCodes.Status503ServiceUnavailable, "capability_unavailable", "Privacy protection is unavailable.");
            if (screen == ClientPageScreenResult.Blocked)
                return CodedProblem(StatusCodes.Status403Forbidden, "privacy_blocked", "Page content was blocked by privacy policy.");
        }
        var eventData = JsonSerializer.Serialize(response, JsonOptions);
        var appendResult = store.TryAppendClientInteractionResponse(value, response.ConnectionId, response, eventData);
        var result = appendResult switch
        {
            ClientInteractionResponseAppendResult.Accepted =>
                Results.Ok(new { response.CorrelationId, accepted = true }),
            ClientInteractionResponseAppendResult.Duplicate =>
                CodedProblem(StatusCodes.Status409Conflict, "conflict", "The client interaction response was already completed."),
            ClientInteractionResponseAppendResult.RequestNotFound =>
                CodedProblem(StatusCodes.Status409Conflict, "conflict", "No matching client interaction request exists."),
            ClientInteractionResponseAppendResult.ConflictingResponse =>
                CodedProblem(StatusCodes.Status409Conflict, "conflict", "A different response already exists for this interaction."),
            ClientInteractionResponseAppendResult.Cancelled =>
                CodedProblem(StatusCodes.Status409Conflict, "conflict", "The client interaction request was cancelled."),
            ClientInteractionResponseAppendResult.SessionNotFound =>
                CodedProblem(StatusCodes.Status404NotFound, "session_not_found", "Session not found."),
            _ => Results.Problem(statusCode: StatusCodes.Status500InternalServerError)
        };
        return result;
    }

    internal static IResult HandleGetSessionEvents(string id, long? after, HttpContext context, InMemorySessionStore store)
    {
        if (after < 0)
            return Results.Problem(statusCode: 400, title: "The session or event position is invalid.");
        if (UlidTryParse(id, out var value))
        {
            if (!TryIdentity(context, out var tenant, out var principal))
                return IdentityError();
            var session = store.Get(value);
            if (session is null || session.TenantId.Value != tenant || session.PrincipalId.Value != principal)
                return Results.Problem(statusCode: 404, title: "Session not found.");
            var ulidWindow = store.GetEventWindow(value, after ?? 0);
            ApplyReplayWindowHeaders(context.Response, ulidWindow);
            return Results.Ok(ulidWindow.Events);
        }

        // UUID public identity path (contract EVENT-V1-PUBLIC): the route UUID is the
        // genuine public session id. It resolves to a runtime ULID for storage lookup
        // only and is never derived from a ULID. Unmapped UUIDs answer 404 so session
        // existence stays concealed, exactly like the legacy ownership check.
        if (!Guid.TryParseExact(id, "D", out var sessionUuid) || sessionUuid == Guid.Empty)
            return Results.Problem(statusCode: 400, title: "The session or event position is invalid.");
        if (!TryIdentity(context, out var uuidTenant, out var uuidPrincipal))
            return IdentityError();
        var resolver = context.RequestServices.GetService<ISessionUuidResolver>();
        if (resolver is null || !resolver.TryResolve(sessionUuid, out var mapped))
            return Results.Problem(statusCode: 404, title: "Session not found.");
        var mappedSession = store.Get(mapped);
        if (mappedSession is null || mappedSession.TenantId.Value != uuidTenant || mappedSession.PrincipalId.Value != uuidPrincipal)
            return Results.Problem(statusCode: 404, title: "Session not found.");

        var window = store.GetEventWindow(mapped, after ?? 0);
        ApplyReplayWindowHeaders(context.Response, window);
        var records = window.Events;
        var canonical = new List<CanonicalAgentEvent>(records.Count);
        foreach (var record in records)
        {
            // Records without genuine stored event UUID/time cannot be projected;
            // answer 422 rather than fabricate metadata (contract EVENT-V1-PUBLIC).
            if (!CanonicalEventEndpointAdapter.TryToCanonical(record, sessionUuid, out var envelope) || envelope is null)
                return Results.Problem(
                    statusCode: StatusCodes.Status422UnprocessableEntity,
                    title: "A stored event lacks genuine canonical identity and cannot be projected.",
                    type: "https://openconnect.dev/problems/legacy-event-without-canonical-identity");
            canonical.Add(envelope);
        }

        return Results.Json(canonical, CanonicalJsonOptions);
    }

    internal static IResult HandleGetSessionEventsFromRequest(string id, HttpContext context, InMemorySessionStore store)
    {
        var query = context.Request.Query;
        var hasAfterSequence = query.ContainsKey("afterSequence");
        var hasAfter = query.ContainsKey("after");
        if (hasAfterSequence && hasAfter ||
            !TryReadCursor(query, hasAfterSequence ? "afterSequence" : "after", out var cursor))
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "The event position is invalid.", type: "https://openconnect.dev/problems/invalid_request");

        return HandleGetSessionEvents(id, cursor, context, store);
    }

    /// <summary>Durable-first UUID resolve for the canonical event route (bridge read side).</summary>
    /// <remarks>
    /// ULID legacy, cursor handling, 404 concealment, 422 projection, and post-resolve dual
    /// ownership checks are identical to <see cref="HandleGetSessionEvents"/>. The only difference
    /// is resolve order: <c>IDurableSessionUuidResolver</c> first (fail-closed null on absent or
    /// foreign), then the process-local <c>ISessionUuidResolver</c> fallback.
    /// </remarks>
    internal static async Task<IResult> HandleGetSessionEventsAsync(string id, long? after, HttpContext context, InMemorySessionStore store, CancellationToken cancellationToken = default)
    {
        if (after < 0)
            return Results.Problem(statusCode: 400, title: "The session or event position is invalid.");
        if (UlidTryParse(id, out var value))
        {
            if (!TryIdentity(context, out var tenant, out var principal))
                return IdentityError();
            var session = store.Get(value);
            if (session is null || session.TenantId.Value != tenant || session.PrincipalId.Value != principal)
                return Results.Problem(statusCode: 404, title: "Session not found.");
            var ulidWindow = store.GetEventWindow(value, after ?? 0);
            ApplyReplayWindowHeaders(context.Response, ulidWindow);
            return Results.Ok(ulidWindow.Events);
        }

        // UUID public identity path (contract EVENT-V1-PUBLIC): the route UUID is the
        // genuine public session id. It resolves to a runtime ULID for storage lookup
        // only and is never derived from a ULID. Unmapped UUIDs answer 404 so session
        // existence stays concealed, exactly like the legacy ownership check.
        if (!Guid.TryParseExact(id, "D", out var sessionUuid) || sessionUuid == Guid.Empty)
            return Results.Problem(statusCode: 400, title: "The session or event position is invalid.");
        if (!TryIdentity(context, out var uuidTenant, out var uuidPrincipal))
            return IdentityError();
        var tenantId = new TenantId(uuidTenant);
        var principalId = new PrincipalId(uuidPrincipal);

        Ulid? mapped = null;
        var durable = context.RequestServices.GetService<IDurableSessionUuidResolver>();
        if (durable is not null)
        {
            var resolved = await durable.ResolveAsync(sessionUuid, tenantId, principalId, cancellationToken).ConfigureAwait(false);
            if (resolved is not null)
                mapped = resolved.Value.Value;
        }

        if (mapped is null)
        {
            var sync = context.RequestServices.GetService<ISessionUuidResolver>();
            if (sync is null || !sync.TryResolve(sessionUuid, out var fallback))
                return Results.Problem(statusCode: 404, title: "Session not found.");
            mapped = fallback;
        }

        var mappedSession = store.Get(mapped.Value);
        if (mappedSession is null || mappedSession.TenantId.Value != uuidTenant || mappedSession.PrincipalId.Value != uuidPrincipal)
            return Results.Problem(statusCode: 404, title: "Session not found.");

        var window = store.GetEventWindow(mapped.Value, after ?? 0);
        ApplyReplayWindowHeaders(context.Response, window);
        var records = window.Events;
        var canonical = new List<CanonicalAgentEvent>(records.Count);
        foreach (var record in records)
        {
            // Records without genuine stored event UUID/time cannot be projected;
            // answer 422 rather than fabricate metadata (contract EVENT-V1-PUBLIC).
            if (!CanonicalEventEndpointAdapter.TryToCanonical(record, sessionUuid, out var envelope) || envelope is null)
                return Results.Problem(
                    statusCode: StatusCodes.Status422UnprocessableEntity,
                    title: "A stored event lacks genuine canonical identity and cannot be projected.",
                    type: "https://openconnect.dev/problems/legacy-event-without-canonical-identity");
            canonical.Add(envelope);
        }

        return Results.Json(canonical, CanonicalJsonOptions);
    }

    private static void ApplyReplayWindowHeaders(HttpResponse response, InMemoryEventJournal.EventReplayWindow window)
    {
        response.Headers["X-OpenConnect-Retention-Limit"] = InMemoryEventJournal.DefaultEventLimit.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (window.OldestAvailableSequence > 0)
            response.Headers["X-OpenConnect-Oldest-Sequence"] = window.OldestAvailableSequence.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (window.HasReplayGap)
            response.Headers["X-OpenConnect-Replay-Gap"] = "true";
    }

    internal static async Task<IResult> HandleGetSessionEventsFromRequestAsync(string id, HttpContext context, InMemorySessionStore store, CancellationToken cancellationToken = default)
    {
        var query = context.Request.Query;
        var hasAfterSequence = query.ContainsKey("afterSequence");
        var hasAfter = query.ContainsKey("after");
        if (hasAfterSequence && hasAfter ||
            !TryReadCursor(query, hasAfterSequence ? "afterSequence" : "after", out var cursor))
            return CodedProblem(StatusCodes.Status400BadRequest, "invalid_request", "The event position is invalid.", "https://openconnect.dev/problems/invalid_request");

        if (context.WebSockets.IsWebSocketRequest)
        {
            await Streaming.SessionWebSocketHandler.HandleAsync(context, id, cursor, store, cancellationToken).ConfigureAwait(false);
            return Results.Empty;
        }

        return await HandleGetSessionEventsAsync(id, cursor, context, store, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<IResult> HandleCreateSessionEventTicketAsync(string id, HttpContext context, InMemorySessionStore store, CancellationToken cancellationToken = default)
    {
        if (!TryIdentity(context, out var tenant, out var principal))
            return IdentityError();

        SessionRecord? session = null;
        if (UlidTryParse(id, out var sessionUlid))
        {
            session = store.Get(sessionUlid);
        }
        else if (Guid.TryParseExact(id, "D", out var sessionUuid) && sessionUuid != Guid.Empty)
        {
            var tenantId = new TenantId(tenant);
            var principalId = new PrincipalId(principal);
            Ulid? mapped = null;
            var durable = context.RequestServices.GetService<IDurableSessionUuidResolver>();
            if (durable is not null)
            {
                var resolved = await durable.ResolveAsync(sessionUuid, tenantId, principalId, cancellationToken).ConfigureAwait(false);
                if (resolved is not null)
                    mapped = resolved.Value.Value;
            }
            if (mapped is null)
            {
                var sync = context.RequestServices.GetService<ISessionUuidResolver>();
                if (sync is not null && sync.TryResolve(sessionUuid, out var fallback))
                    mapped = fallback;
            }
            if (mapped is not null)
                session = store.Get(mapped.Value);
        }
        else
        {
            return CodedProblem(StatusCodes.Status400BadRequest, "invalid_request", "The session ID is invalid.");
        }

        if (session is null || session.TenantId.Value != tenant || session.PrincipalId.Value != principal)
            return CodedProblem(StatusCodes.Status404NotFound, "session_not_found", "Session not found.");

        var ticketStore = SessionEventTicketStores.GetOrCreateValue(store);
        var timeProvider = context.RequestServices.GetService<TimeProvider>();
        try
        {
            var (ticket, expiresAt) = ticketStore.Issue(id, context.User, timeProvider);
            return Results.Json(new { ticket, expiresAt }, statusCode: StatusCodes.Status201Created);
        }
        catch (InvalidOperationException)
        {
            return CodedProblem(StatusCodes.Status503ServiceUnavailable, "capability_unavailable", "Session event ticket capacity is currently exhausted.");
        }
    }

    internal static async Task HandleStreamSessionEventsAsync(string id, HttpContext context, InMemorySessionStore store, CancellationToken cancellationToken = default)
    {
        var query = context.Request.Query;
        var hasAfterSequence = query.ContainsKey("afterSequence");
        var hasAfter = query.ContainsKey("after");
        if (hasAfterSequence && hasAfter ||
            !TryReadCursor(query, hasAfterSequence ? "afterSequence" : "after", out var cursor))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("The event position is invalid.", cancellationToken).ConfigureAwait(false);
            return;
        }

        var ticket = query.TryGetValue("ticket", out var ticketValues) && ticketValues.Count == 1
            ? ticketValues[0]
            : null;
        if (!string.IsNullOrEmpty(ticket))
        {
            var ticketStore = SessionEventTicketStores.GetOrCreateValue(store);
            var timeProvider = context.RequestServices.GetService<TimeProvider>();
            if (!ticketStore.TryRedeem(ticket, id, out var ticketPrincipal, timeProvider) || ticketPrincipal is null)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await context.Response.WriteAsync("Invalid or expired session event ticket.", cancellationToken).ConfigureAwait(false);
                return;
            }
            context.User = ticketPrincipal;
        }
        else if (context.User.Identity?.IsAuthenticated != true)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsync("Authentication required.", cancellationToken).ConfigureAwait(false);
            return;
        }

        await Streaming.SessionWebSocketHandler.HandleAsync(context, id, cursor, store, cancellationToken).ConfigureAwait(false);
    }

    private static bool TryReadCursor(IQueryCollection query, string name, out long? cursor)
    {
        cursor = 0;
        if (!query.ContainsKey(name))
            return true;

        var values = query[name];
        if (values.Count != 1 || !long.TryParse(values[0], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed))
            return false;

        cursor = parsed;
        return parsed >= 0;
    }

    // Canonical public envelope serialization (contract EVENT-V1-PUBLIC only):
    // emits occurredAt as Zulu UTC ("...Z"), preserving the genuine instant.
    // Legacy EventRecord responses above intentionally keep Results.Ok untouched.
    private static readonly JsonSerializerOptions CanonicalJsonOptions = CreateCanonicalJsonOptions();

    private static JsonSerializerOptions CreateCanonicalJsonOptions()
    {
        var options = OpenConnectHttpJson.CreateOptions();
        options.Converters.Add(new ZuluDateTimeOffsetConverter());
        return options;
    }

    private sealed class ZuluDateTimeOffsetConverter : System.Text.Json.Serialization.JsonConverter<DateTimeOffset>
    {
        public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => reader.GetDateTimeOffset();

        public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options)
        {
            var text = value.UtcDateTime.ToString("o", System.Globalization.CultureInfo.InvariantCulture);
            if (text.EndsWith("Z", StringComparison.Ordinal) && text.Contains('.'))
                text = text.TrimEnd('Z').TrimEnd('0').TrimEnd('.') + "Z";
            writer.WriteStringValue(text);
        }
    }

    private static bool TryIdentity(HttpContext context, out Ulid tenant, out Ulid principal)
    {
        var tenantValid = UlidTryParse(context.User.FindFirstValue("tenant_id"), out tenant);
        var principalValid = UlidTryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? context.User.FindFirstValue("sub"), out principal);
        return tenantValid && principalValid;
    }

    private static IResult CodedProblem(int statusCode, string code, string title, string? type = null) =>
        Results.Problem(
            statusCode: statusCode,
            title: title,
            type: type,
            extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = code });

    private static IResult IdentityError() =>
        CodedProblem(StatusCodes.Status403Forbidden, "forbidden", "The authenticated identity is missing required tenant or subject claims.");

    private static bool IsStorageUnavailable(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
            if (current is DbException or TimeoutException or IOException)
                return true;
        return false;
    }

    private static IResult IdentifierJson(object value, int statusCode, string? location = null) =>
        new IdentifierJsonResult(value, statusCode, location);

    internal static IResult HandleCapabilities(IServiceProvider services) => Results.Ok(services.GetService<ICapabilityRegistry>()?.GetReady(CapabilityKind.Model) ?? Array.Empty<CapabilityDescriptor>());

    // Preserve the existing model-only endpoint while exposing all ready registry kinds.
    internal static IResult HandleReadyCapabilities(IServiceProvider services)
    {
        var registry = services.GetService<ICapabilityRegistry>();
        var capabilities = registry is null ? Array.Empty<CapabilityDescriptor>() :
            Enum.GetValues<CapabilityKind>().SelectMany(registry.GetReady)
                .OrderBy(item => item.Id.Value, StringComparer.Ordinal).ToArray();
        return Results.Ok(capabilities);
    }

    /// <summary>Claim type listing the agent ids a principal may discover through <c>GET /openconnect/v1/components</c>. The value <c>*</c> grants all agents.</summary>
    internal const string ComponentAccessClaimType = "openconnect_agent";

    /// <summary>Public projection of an agent definition. Excludes instructions, policies, budgets, model requirements and operational identity references.</summary>
    internal sealed record ComponentSummary(string Id, string Name, string Version);

    internal static IResult HandleComponents(HttpContext context, IServiceProvider services)
    {
        if (context.User.Identity?.IsAuthenticated != true)
            return Results.Unauthorized();

        var granted = context.User.FindAll(ComponentAccessClaimType).Select(claim => claim.Value).ToHashSet(StringComparer.Ordinal);
        var definitions = services.GetService<IAgentDefinitionRegistry>()?.GetAll() ?? Array.Empty<AgentDefinition>();
        var visible = granted.Count == 0
            ? []
            : definitions
                .Where(definition => granted.Contains("*") || granted.Contains(definition.Id.Value))
                .Select(definition => new ComponentSummary(definition.Id.Value, definition.Name, definition.Version))
                .ToArray();
        return Results.Ok(visible);
    }

    internal static IResult HandleReady(IServiceProvider services) => services.GetService<InMemoryTaskStore>() is not null && services.GetService<InMemorySessionStore>() is not null
        ? Results.Ok(new { status = "ready" }) : Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Service is not ready.");

    private static bool UlidTryParse(string? text, out Ulid value)
    {
        try
        {
            var parsed = Ulid.Parse(text ?? string.Empty);
            if (parsed == default || !string.Equals(parsed.ToString(), text, StringComparison.Ordinal))
            {
                value = default;
                return false;
            }

            value = parsed;
            return true;
        }
        catch (FormatException) { value = default; return false; }
    }

    private sealed class IdentifierJsonResult(object value, int statusCode, string? location) : IResult
    {
        private static readonly JsonSerializerOptions JsonOptions = OpenConnectHttpJson.CreateOptions();

        public async Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = statusCode;
            httpContext.Response.ContentType = "application/json; charset=utf-8";
            if (location is not null)
                httpContext.Response.Headers["Location"] = location;
            await JsonSerializer.SerializeAsync(httpContext.Response.Body, value, value.GetType(), JsonOptions, httpContext.RequestAborted);
        }
    }
}

/// <summary>Task submission body. Tenant and principal are always taken from authenticated claims.</summary>
public sealed record TaskRequest(string ClientTaskId, string? Message = null, string? SessionId = null)
{
    /// <summary>Untrusted connection identifier checked against the authenticated session.</summary>
    public string? ClientConnectionId { get; init; }
    internal string? BoundConnectionId { get; init; }
    internal HostTaskAuthorization? BoundAuthorization { get; init; }
}
public sealed record SessionRequest(string? Name = null);
public sealed record SessionRecord(SessionId Id, TenantId TenantId, PrincipalId PrincipalId, DateTimeOffset CreatedAt);

/// <summary>Process-local task/idempotency store, replaceable by durable persistence.</summary>
public sealed class InMemoryTaskStore : ITaskLifecycleStore
{
    private readonly ConcurrentDictionary<Ulid, TaskRecord> _byId = new();

    internal Task<TaskRecord?> GetAsync(Ulid id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _byId.TryGetValue(id, out var task);
        return Task.FromResult(task);
    }

    internal TaskRecord? Find(Ulid id) => _byId.GetValueOrDefault(id);
    internal IReadOnlyCollection<TaskRecord> All() => _byId.Values.ToArray();
    internal void Put(TaskRecord record) => _byId[record.Id.Value] = record;
    internal bool TryRemove(Ulid id) => _byId.TryRemove(id, out _);

    /// <inheritdoc />
    public Task<TaskRecord?> TransitionAsync(TaskId taskId, TenantId tenantId, PrincipalId principalId, AgentRunState expectedState, AgentRunState newState, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        while (_byId.TryGetValue(taskId.Value, out var current))
        {
            if (current.TenantId != tenantId || current.PrincipalId != principalId || current.State != expectedState)
                return Task.FromResult<TaskRecord?>(null);
            var updated = current with { State = newState };
            if (_byId.TryUpdate(taskId.Value, updated, current))
                return Task.FromResult<TaskRecord?>(updated);
        }
        return Task.FromResult<TaskRecord?>(null);
    }

    internal Task<TaskRecord?> CancelAsync(Ulid id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        while (_byId.TryGetValue(id, out var current))
        {
            if (current.State is AgentRunState.Completed or AgentRunState.Failed or AgentRunState.Cancelled)
                return Task.FromResult<TaskRecord?>(current);
            var updated = current with { State = AgentRunState.Cancelled };
            if (_byId.TryUpdate(id, updated, current))
                return Task.FromResult<TaskRecord?>(updated);
        }
        return Task.FromResult<TaskRecord?>(null);
    }

}

/// <summary>Configurable retention and capacity limits for <see cref="InMemorySessionStore"/>.</summary>
public sealed class InMemorySessionStoreOptions
{
    /// <summary>Maximum active sessions retained per (tenant, principal) pair. Defaults to 100.</summary>
    public int MaxSessionsPerPrincipal { get; set; } = 100;

    /// <summary>Maximum total active sessions retained across the host. Defaults to 10,000.</summary>
    public int MaxTotalSessions { get; set; } = 10_000;

    /// <summary>Idle time-to-live after which untouched sessions and their journal state are evicted. Defaults to 24 hours; zero or negative disables idle expiry.</summary>
    public TimeSpan SessionIdleTtl { get; set; } = TimeSpan.FromHours(24);
}

/// <summary>Thrown when creating a session would exceed configured <see cref="InMemorySessionStoreOptions"/> limits.</summary>
public sealed class SessionLimitExceededException : InvalidOperationException
{
    public SessionLimitExceededException(string message) : base(message) { }
}

/// <summary>Process-local session and bounded event store.</summary>
public sealed class InMemorySessionStore : IClientInteractionBroker
{
    private const int EventLimit = 1000;
    private static readonly JsonSerializerOptions InteractionJsonOptions = OpenConnectHttpJson.CreateOptions();
    private readonly ConcurrentDictionary<Ulid, SessionRecord> _sessions = new();
    private readonly ConcurrentDictionary<Ulid, DateTimeOffset> _lastAccessed = new();
    private readonly object _createGate = new();
    private readonly InMemoryEventJournal _journal;
    private readonly InMemorySessionStoreOptions _options;
    private readonly TimeProvider _timeProvider;

    public InMemorySessionStore() : this(new InMemoryEventJournal(), null, null) { }

    public InMemorySessionStore(InMemoryEventJournal journal) : this(journal, null, null) { }

    public InMemorySessionStore(InMemoryEventJournal journal, InMemorySessionStoreOptions? options, TimeProvider? timeProvider = null)
    {
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _options = options ?? new InMemorySessionStoreOptions();
        if (_options.MaxSessionsPerPrincipal < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxSessionsPerPrincipal must be positive.");
        if (_options.MaxTotalSessions < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxTotalSessions must be positive.");
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public SessionRecord Create(TenantId tenant, PrincipalId principal)
    {
        lock (_createGate)
        {
            var now = _timeProvider.GetUtcNow();
            EvictExpiredSessionsLocked(now);

            if (_sessions.Count >= _options.MaxTotalSessions)
                throw new SessionLimitExceededException($"Host session limit ({_options.MaxTotalSessions}) exceeded.");

            var principalCount = _sessions.Values.Count(s => s.TenantId == tenant && s.PrincipalId == principal);
            if (principalCount >= _options.MaxSessionsPerPrincipal)
                throw new SessionLimitExceededException($"Per-principal session limit ({_options.MaxSessionsPerPrincipal}) exceeded.");

            var session = new SessionRecord(new SessionId(Ulid.NewUlid()), tenant, principal, now);
            _sessions[session.Id.Value] = session;
            _lastAccessed[session.Id.Value] = now;
            return session;
        }
    }

    public SessionRecord? Get(Ulid id)
    {
        if (!_sessions.TryGetValue(id, out var session))
            return null;
        var now = _timeProvider.GetUtcNow();
        if (IsExpired(id, session.CreatedAt, now))
        {
            Remove(id);
            return null;
        }
        _lastAccessed[id] = now;
        return session;
    }

    internal bool TryRestore(OpenConnect.Abstractions.Persistence.SessionRecord record)
    {
        if (record.CreatedAt is not { } createdAt || createdAt == default)
            return false;
        var restored = new SessionRecord(record.Id, record.TenantId, record.PrincipalId, createdAt);
        var current = _sessions.GetOrAdd(record.Id.Value, restored);
        _lastAccessed.TryAdd(record.Id.Value, _timeProvider.GetUtcNow());
        return current.TenantId == record.TenantId && current.PrincipalId == record.PrincipalId;
    }

    internal int Count => _sessions.Count;

    internal bool Remove(Ulid id)
    {
        var removed = _sessions.TryRemove(id, out _);
        _lastAccessed.TryRemove(id, out _);
        _journal.RemoveSession(new SessionId(id));
        return removed;
    }

    private bool IsExpired(Ulid id, DateTimeOffset createdAt, DateTimeOffset now)
    {
        if (_options.SessionIdleTtl <= TimeSpan.Zero)
            return false;
        var last = _lastAccessed.TryGetValue(id, out var touched) ? touched : createdAt;
        return (now - last) >= _options.SessionIdleTtl;
    }

    private void EvictExpiredSessionsLocked(DateTimeOffset now)
    {
        if (_options.SessionIdleTtl <= TimeSpan.Zero)
            return;
        foreach (var pair in _sessions)
        {
            if (IsExpired(pair.Key, pair.Value.CreatedAt, now))
                Remove(pair.Key);
        }
    }

    public IReadOnlyList<EventRecord> GetEvents(Ulid id, long afterSequence) => _journal.GetEvents(new SessionId(id), afterSequence);
    internal InMemoryEventJournal.EventReplayWindow GetEventWindow(Ulid id, long afterSequence) => _journal.GetEventWindow(new SessionId(id), afterSequence);
    internal int GetConnectionCount(SessionId id) => _journal.GetConnectionCount(id);
    internal InMemoryEventJournal.BoundConnectionRegistration? RegisterBoundConnection(SessionRecord session) =>
        _journal.TryRegisterBoundConnection(session.Id, session.TenantId, session.PrincipalId);
    internal bool IsInteractionEventForConnection(EventRecord record, string connectionId) =>
        _journal.IsInteractionEventForConnection(record, connectionId);
    internal bool TryExpirePendingInteraction(SessionId sessionId, string correlationId) =>
        _journal.TryExpirePendingInteraction(sessionId, correlationId);
    internal InMemoryEventJournal.ConnectionClaim? TryClaimSoleConnection(SessionId id) => _journal.TryClaimSoleConnection(id);

    internal ClientInteractionResponseAppendResult TryAppendClientInteractionResponse(
        Ulid id, string connectionId, ClientInteractionResponse response, string eventData)
    {
        if (!_sessions.TryGetValue(id, out var session))
            return ClientInteractionResponseAppendResult.SessionNotFound;
        return _journal.TryAppendBoundClientInteractionResponse(connectionId, session.Id, session.TenantId,
            session.PrincipalId, response, eventData);
    }

    internal long AppendEvent(Ulid id, string type, string data)
    {
        if (!_sessions.ContainsKey(id))
            throw new KeyNotFoundException("Session not found.");
        return _journal.Append(new EventRecord(new SessionId(id), 0, type, data));
    }

    public Task<long> AppendEventAsync(Ulid id, string type, string data, CancellationToken cancellationToken = default)
    {
        if (!_sessions.ContainsKey(id))
            throw new KeyNotFoundException("Session not found.");
        return _journal.AppendAsync(new EventRecord(new SessionId(id), 0, type, data), cancellationToken);
    }

    /// <summary>Appends an event associated with a task in an existing session.</summary>
    public Task<long> AppendTaskEventAsync(Ulid id, TaskId taskId, string type, string data, CancellationToken cancellationToken = default)
    {
        if (!_sessions.ContainsKey(id))
            throw new KeyNotFoundException("Session not found.");
        return _journal.AppendAsync(new EventRecord(new SessionId(id), 0, type, data) { TaskId = taskId.Value.ToString() }, cancellationToken);
    }

    public async Task<ClientInteractionResponse?> RequestAsync(SessionId sessionId, ClientInteractionRequest request,
        string expectedResultKind, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var operationResultKind = request.Operation switch
        {
            "get_current_page" or "get_alert" or "get_select_options" => "page",
            "infer_plan" => "plan",
            "execute" or "navigate" or "inspect" or "await_state" or "highlight" or "clear_highlight" => "action",
            _ => null
        };
        if (sessionId.Value == default || !_sessions.ContainsKey(sessionId.Value) ||
            !Guid.TryParseExact(request.CorrelationId, "D", out var correlationId) || correlationId == Guid.Empty ||
            expectedResultKind is not ("page" or "plan" or "action") || operationResultKind != expectedResultKind ||
            request.OriginTool is not (null or "liveui_click_and_observe_text") ||
            timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(2))
            throw new ArgumentException("The client interaction request is invalid.", nameof(request));

        var session = _sessions[sessionId.Value];
        var connectionId = _journal.TryClaimAndBindPendingInteraction(sessionId, session.TenantId,
            session.PrincipalId, request.CorrelationId, request.ConnectionId);
        if (connectionId is null)
            return null;
        request = request with { ConnectionId = connectionId };
        var requestSequence = await AppendEventAsync(sessionId.Value, ClientInteractionEventTypes.Request,
            JsonSerializer.Serialize(request, InteractionJsonOptions), cancellationToken).ConfigureAwait(false);
        using var responseTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        responseTimeout.CancelAfter(timeout);
        var cursor = requestSequence;
        var delay = TimeSpan.FromMilliseconds(40);

        try
        {
            while (true)
            {
                foreach (var record in GetEvents(sessionId.Value, cursor))
                {
                    cursor = Math.Max(cursor, record.Sequence);
                    if (!record.Type.Equals(ClientInteractionEventTypes.Response, StringComparison.Ordinal))
                        continue;
                    ClientInteractionResponse? response;
                    try
                    { response = JsonSerializer.Deserialize<ClientInteractionResponse>(record.Data, InteractionJsonOptions); }
                    catch (JsonException) { continue; }
                    if (response?.CorrelationId == request.CorrelationId && response.ResultKind == expectedResultKind)
                        return response;
                }

                if (_journal.IsPendingInteractionDisconnected(sessionId, request.CorrelationId, connectionId))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return null;
                }
                await Task.Delay(delay, responseTimeout.Token).ConfigureAwait(false);
                delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 500));
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (!_journal.TryExpirePendingInteraction(sessionId, request.CorrelationId))
            {
                var response = GetEvents(sessionId.Value, requestSequence)
                    .Where(record => record.Type.Equals(ClientInteractionEventTypes.Response, StringComparison.Ordinal))
                    .Select(record =>
                    {
                        try
                        { return JsonSerializer.Deserialize<ClientInteractionResponse>(record.Data, InteractionJsonOptions); }
                        catch (JsonException) { return null; }
                    })
                    .FirstOrDefault(response => response?.CorrelationId == request.CorrelationId &&
                                                response.ResultKind == expectedResultKind);
                if (response is not null)
                    return response;
            }
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _journal.TryExpirePendingInteraction(sessionId, request.CorrelationId);
            try
            {
                await AppendEventAsync(sessionId.Value, ClientInteractionEventTypes.Cancellation,
                    JsonSerializer.Serialize(new ClientInteractionCancellation(request.CorrelationId), InteractionJsonOptions),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Preserve the caller's cancellation even if the session is already gone.
            }
            throw;
        }
    }
}
