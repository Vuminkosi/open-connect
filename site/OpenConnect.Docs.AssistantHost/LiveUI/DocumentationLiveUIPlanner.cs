using System.Security.Claims;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Persistence;
using OpenConnect.Hosting.AspNetCore;
using OpenConnect.LiveUI;
using OpenConnect.LiveUI.Inference;
using OpenConnect.Privacy;

namespace OpenConnect.Docs.AssistantHost.LiveUI;

internal interface IDocumentationWorkerPlanner
{
    Task<LiveUIInferenceAvailability> GetAvailabilityAsync(CancellationToken cancellationToken);
    Task<LiveUIInferenceResult> GenerateAsync(LiveUIInferenceRequest request, CancellationToken cancellationToken);
}

internal sealed class DocumentationWorkerPlanner(IServiceProvider services) : IDocumentationWorkerPlanner
{
    public Task<LiveUIInferenceAvailability> GetAvailabilityAsync(CancellationToken cancellationToken)
    {
        if (services.GetService<CloudLiveUIInferenceProvider>() is { } cloudProvider)
            return cloudProvider.GetAvailabilityAsync(cancellationToken);
        if (services.GetService<LocalWorkerLiveUIInferenceProvider>() is { } localProvider)
            return localProvider.GetAvailabilityAsync(cancellationToken);
        return Task.FromResult(new LiveUIInferenceAvailability(LiveUIInferenceProviderKind.Gateway,
            LiveUIInferenceAvailabilityStatus.Unavailable, Reason: "worker_not_configured"));
    }

    public Task<LiveUIInferenceResult> GenerateAsync(LiveUIInferenceRequest request, CancellationToken cancellationToken)
    {
        if (services.GetService<CloudLiveUIInferenceProvider>() is { } cloudProvider)
            return cloudProvider.GeneratePlanAsync(request, cancellationToken);
        if (services.GetService<LocalWorkerLiveUIInferenceProvider>() is { } localProvider)
            return localProvider.GeneratePlanAsync(request, cancellationToken);
        return Task.FromResult(new LiveUIInferenceResult(LiveUIInferenceProviderKind.Gateway, null, "worker_unavailable"));
    }
}

internal sealed record DocumentationPlanResult(int Status, GatewayLiveUIInferenceResponse? Response = null);

internal sealed class DocumentationLiveUIPlanner(
    InMemorySessionStore sessions,
    IPrivacyFirewall firewall,
    IDocumentationWorkerPlanner worker,
    ISessionStore? durableSessions = null)
{
    public async Task<DocumentationPlanResult> GenerateAsync(GatewayLiveUIInferenceRequest? envelope,
        ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (envelope?.Request is not { } input ||
            (!(Guid.TryParseExact(envelope.RequestId, "D", out var requestId) || Guid.TryParseExact(envelope.RequestId, "N", out requestId)) || requestId == Guid.Empty) ||
            !Guid.TryParseExact(envelope.ExecutionId, "N", out var executionId) || executionId == Guid.Empty ||
            input.Intent is not { Length: > 0 and <= 8000 } || input.SessionId is not { Length: 26 } ||
            input.RouteId is not { Length: > 0 and <= 256 } || input.SchemaVersion != LiveUISchema.CurrentVersion ||
            input.ManifestHash is not { Length: > 0 and <= 128 } || input.Capabilities is null ||
            input.Capabilities.Count is < 1 or > 512 || input.Capabilities.Any(capability =>
                capability is null || capability.TargetId is not { Length: > 0 and <= 256 } || capability.Label is { Length: > 256 } ||
                capability.Actions is null || capability.Actions.Count is < 1 or > 16 ||
                capability.Actions.Any(action => action is not { Length: > 0 and <= 32 })) ||
            input.Capabilities.Select(capability => capability.TargetId).Distinct(StringComparer.Ordinal).Count() != input.Capabilities.Count)
            return new(StatusCodes.Status400BadRequest);

        Ulid tenant, subject, sessionId;
        try
        {
            tenant = Ulid.Parse(principal.FindFirstValue("tenant_id") ?? "");
            subject = Ulid.Parse(principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? "");
            sessionId = Ulid.Parse(input.SessionId);
        }
        catch (FormatException) { return new(StatusCodes.Status404NotFound); }

        var tenantId = new TenantId(tenant);
        var principalId = new PrincipalId(subject);
        var typedSessionId = new SessionId(sessionId);
        var session = sessions.Get(sessionId);
        var authorizedSession = session is not null && session.TenantId == tenantId && session.PrincipalId == principalId;
        if (!authorizedSession && durableSessions is not null)
        {
            var durable = await durableSessions.GetAsync(typedSessionId, tenantId, principalId, cancellationToken);
            authorizedSession = durable is not null && durable.TenantId == tenantId && durable.PrincipalId == principalId;
        }
        if (!authorizedSession)
            return new(StatusCodes.Status404NotFound);
        if (!firewall.Enabled)
            return new(StatusCodes.Status403Forbidden);

        try
        {
            var request = input with { RequestId = envelope.RequestId, ExecutionId = envelope.ExecutionId };
            var screened = await LiveUIWorkerPrivacyScreen.PrepareAsync(request, firewall,
                new EgressContext(tenantId, principalId, typedSessionId, EgressDestination.Worker), cancellationToken);
            var result = await worker.GenerateAsync(screened, cancellationToken);
            if (result.Provider is not (LiveUIInferenceProviderKind.LocalWorker or LiveUIInferenceProviderKind.Gateway))
                return new(StatusCodes.Status503ServiceUnavailable);
            if (result.Plan is { } plan && (result.Outcome != "completed" || plan.Actions is null || plan.Actions.Any(action => action is null ||
                action.Type is null || action.TargetId is null) ||
                !new LiveUIActionPlanValidator().Validate(screened, plan, 8, out _)))
                result = new(result.Provider, null, "invalid_plan");
            if (result.Plan is { } validPlan)
                await PrivacyJsonInspection.DemandUnchangedAsync(firewall, JsonSerializer.SerializeToElement(validPlan),
                    new EgressContext(tenantId, principalId, typedSessionId, EgressDestination.Output), cancellationToken);
            return new(StatusCodes.Status200OK, new GatewayLiveUIInferenceResponse(envelope.RequestId, envelope.ExecutionId, result));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (PrivacyBlockedException) { return new(StatusCodes.Status403Forbidden); }
        catch (Exception) { return new(StatusCodes.Status503ServiceUnavailable); }
    }
}
