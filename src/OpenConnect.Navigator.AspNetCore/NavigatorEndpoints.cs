using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using OpenConnect.Abstractions;
using OpenConnect.Navigator;

namespace OpenConnect.Navigator.AspNetCore;

public static class NavigatorEndpoints
{
    public static IEndpointRouteBuilder MapOpenConnectNavigator(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var group = endpoints.MapGroup("/openconnect/v1/navigator").RequireAuthorization();
        group.MapGet("/targets", Targets);
        group.MapPost("/sessions", Create);
        group.MapGet("/sessions/{id}", Get);
        group.MapPost("/sessions/{id}/tours", Tour);
        group.MapPost("/sessions/{id}/commands", Command);
        group.MapPost("/sessions/{id}/approvals", Approval);
        group.MapPost("/sessions/{id}/commands/{commandId}/execute", ExecuteApproved);
        group.MapGet("/sessions/{id}/events", Events);
        return endpoints;
    }

    private static IResult Targets(string? routeId, HttpContext context, NavigatorTargetRegistry registry)
    {
        if (!Identity(context, out var tenant, out var principal))
            return Forbidden();
        if (string.IsNullOrWhiteSpace(routeId) || routeId.Length > 256)
            return Results.BadRequest();
        var scope = new NavigatorTargetScope(tenant, principal, routeId, Capabilities(context));
        return Results.Ok(registry.ListByRoute(routeId, scope));
    }

    private static IResult Create(CreateSessionRequest? request, HttpContext context, INavigatorSessionStore store)
    {
        if (!Identity(context, out var tenant, out var principal))
            return Forbidden();
        if (request is null || string.IsNullOrWhiteSpace(request.ClientInstance) || request.ClientInstance.Length > 128 ||
            string.IsNullOrWhiteSpace(request.RouteId) || request.RouteId.Length > 256)
            return Results.BadRequest();
        var session = store.Create(tenant, principal, request.ClientInstance, request.RouteId);
        return Results.Created($"/openconnect/v1/navigator/sessions/{session.Id}", SessionDto(session));
    }

    private static IResult Get(string id, HttpContext context, INavigatorSessionStore store)
    {
        if (!Identity(context, out var tenant, out var principal))
            return Forbidden();
        var session = store.Get(id, tenant, principal);
        return session is null ? Results.NotFound() : Results.Ok(SessionDto(session));
    }

    private static IResult Tour(string id, NavigatorTourPlan? plan, HttpContext context, INavigatorSessionStore store, IOptions<NavigatorOptions> options)
    {
        if (!Identity(context, out var tenant, out var principal))
            return Forbidden();
        if (store.Get(id, tenant, principal) is null)
            return Results.NotFound();
        if (plan is null)
            return Results.BadRequest();
        try
        { new NavigatorTourValidator(options.Value.Onboarding.MaxSteps).Validate(plan); }
        catch (ArgumentException) { return Results.ValidationProblem(new Dictionary<string, string[]> { ["tour"] = ["The tour is invalid or exceeds the allowed limits."] }); }
        var now = DateTimeOffset.UtcNow;
        if (!store.TransitionState(id, tenant, principal, NavigatorSessionState.Running, now) ||
            !store.AcceptTour(id, tenant, principal, plan, now))
            return Results.Conflict();
        AppendSafeEvent(store, id, tenant, principal, "navigator.session.tour-accepted", now, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["tourId"] = SafeMeta(plan.TourId),
            ["routeId"] = SafeMeta(plan.RouteId),
            ["stepCount"] = plan.Steps.Count.ToString(CultureInfo.InvariantCulture)
        });
        return Results.Accepted(value: plan);
    }

    private static IResult Command(string id, CommandRequest? request, HttpContext context, INavigatorSessionStore store, NavigatorTargetRegistry registry)
    {
        if (!Identity(context, out var tenant, out var principal))
            return Forbidden();
        var session = store.Get(id, tenant, principal);
        if (session is null)
            return Results.NotFound();
        if (request?.Command is null)
            return Results.BadRequest();
        var capabilities = Capabilities(context);
        var scope = new NavigatorTargetScope(tenant, principal, session.RouteId, capabilities);
        var target = registry.Resolve(request.Command.TargetId, scope).SingleOrDefault();
        if (target is null)
            return Results.Problem(statusCode: 403, title: "Command target is not authorized.");
        var risk = NavigatorRiskClassifier.Classify(request.Command.Action, true, true,
            string.Equals(target.Descriptor.Sensitivity, "sensitive", StringComparison.OrdinalIgnoreCase));
        if (risk == NavigatorActionRisk.Forbidden)
            return Results.Problem(statusCode: 403, title: "Command is not authorized.");
        var now = DateTimeOffset.UtcNow;
        if (risk is NavigatorActionRisk.Mutation or NavigatorActionRisk.Sensitive)
        {
            if (!store.TransitionState(id, tenant, principal, NavigatorSessionState.AwaitingApproval, now))
                return Results.Conflict();
            var expiresAt = now.AddMinutes(5);
            if (!store.AddPending(id, request.Command, tenant, principal, expiresAt))
                return Results.Conflict();
            AppendSafeEvent(store, id, tenant, principal, "command.pending", now, new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["commandId"] = SafeMeta(request.Command.CommandId),
                ["action"] = ToKebabCase(request.Command.Action.ToString()),
                ["targetId"] = SafeMeta(request.Command.TargetId)
            });
            return Results.Json(new { pendingCommandId = request.Command.CommandId, approvalRequired = true }, statusCode: 428);
        }

        if (!string.IsNullOrWhiteSpace(request.Command.IdempotencyKey))
        {
            var existing = store.GetReceipt(tenant, principal, request.Command.IdempotencyKey, now);
            if (existing is not null)
            {
                var argsHash = CommandGrant.ComputeArgsHash(request.Command.Args);
                if (!StringComparer.Ordinal.Equals(existing.CommandId, request.Command.CommandId) ||
                    !StringComparer.Ordinal.Equals(existing.ArgumentsHash, argsHash))
                    return Results.Conflict();
                return ExecutionOk(existing, request.Command, now.AddMinutes(1));
            }
        }

        if (!store.TransitionState(id, tenant, principal, NavigatorSessionState.Running, now))
            return Results.Conflict();
        return ExecuteCommand(id, request.Command, tenant, principal, capabilities, store, registry);
    }

    private static IResult ExecuteApproved(string id, string commandId, HttpContext context, INavigatorSessionStore store, NavigatorTargetRegistry registry)
    {
        if (!Identity(context, out var tenant, out var principal))
            return Forbidden();
        if (store.Get(id, tenant, principal) is null)
            return Results.NotFound();
        var now = DateTimeOffset.UtcNow;
        var command = store.ConsumeApproved(id, commandId, tenant, principal, now);
        if (command is null)
            return Results.Problem(statusCode: 403, title: "Approval is invalid, expired, or already used.");
        if (!store.TransitionState(id, tenant, principal, NavigatorSessionState.Running, now))
            return Results.Conflict();
        return ExecuteCommand(id, command, tenant, principal, Capabilities(context), store, registry);
    }

    private static IResult ExecuteCommand(string id, NavigatorCommand command, string tenant, string principal,
        IReadOnlySet<string> capabilities, INavigatorSessionStore store, NavigatorTargetRegistry registry)
    {
        var session = store.Get(id, tenant, principal)!;
        var scope = new NavigatorTargetScope(tenant, principal, session.RouteId, capabilities);
        var target = registry.Resolve(command.TargetId, scope).SingleOrDefault();
        if (target is null)
            return Results.Problem(statusCode: 403, title: "Command target is not authorized.");
        var now = DateTimeOffset.UtcNow;
        var grant = store.IssueGrant(id, command, tenant, principal, target, now);
        if (grant is null)
            return Results.Conflict();
        var normalizedArgs = System.Text.Json.JsonSerializer.Serialize(command.Args);
        if (!registry.TryValidate(grant, normalizedArgs, tenant, principal, id, command.ExpectedVersion, now, out _) ||
            !store.Execute(id, command, grant, now))
            return Results.Problem(statusCode: 403, title: "Command is not authorized.");
        var receipt = store.SaveReceipt(id, tenant, principal, command, grant, now);
        if (receipt is null)
            return Results.Problem(statusCode: 403, title: "Command receipt could not be persisted.");
        AppendSafeEvent(store, id, tenant, principal, "command.executed", now, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["commandId"] = SafeMeta(command.CommandId),
            ["receiptId"] = SafeMeta(receipt.ReceiptId),
            ["outcome"] = SafeMeta(receipt.Outcome)
        });
        return ExecutionOk(receipt, grant);
    }

    private static IResult Approval(string id, ApprovalRequest? request, HttpContext context, INavigatorSessionStore store)
    {
        if (!Identity(context, out var tenant, out var principal))
            return Forbidden();
        if (store.Get(id, tenant, principal) is null)
            return Results.NotFound();
        if (request is null || string.IsNullOrWhiteSpace(request.CommandId) || string.IsNullOrWhiteSpace(request.ArgsHash))
            return Results.BadRequest();
        var now = DateTimeOffset.UtcNow;
        // R-ID-005: approval records authorization only; execution consumes it separately exactly once.
        if (!store.ApprovePending(id, request.CommandId, request.ArgsHash, tenant, principal, now))
            return Results.Problem(statusCode: 403, title: "Approval is invalid or expired.");
        _ = store.TransitionState(id, tenant, principal, NavigatorSessionState.Running, now);
        AppendSafeEvent(store, id, tenant, principal, "command.approved", now, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["commandId"] = SafeMeta(request.CommandId)
        });
        return Results.Ok(new { approved = true });
    }

    /// <summary>Reads the session event stream; this endpoint never appends or mutates events.</summary>
    private static async Task<IResult> Events(string id, long? after, HttpContext context, INavigatorSessionStore store,
        Outbox.NavigatorWsDeliveryAdapter delivery, string? consumerId = null)
    {
        if (after < 0)
            return Results.BadRequest();
        if (!Identity(context, out var tenant, out var principal))
            return Forbidden();
        if (string.IsNullOrWhiteSpace(consumerId))
            consumerId = principal;
        if (consumerId.Length > 128 || consumerId.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ':' and not '_' and not '-'))
            return Results.BadRequest();
        var serverAuthContext = Outbox.NavigatorServerAuthContext.FromServerPrincipal(context.User, id);
        if (store.Get(serverAuthContext.SessionId, serverAuthContext.TenantId, serverAuthContext.PrincipalId) is null)
            return Results.NotFound();
        var projected = new List<OpenConnect.Navigator.Events.CommittedNavigatorEvent>();
        foreach (var value in store.Events(id, serverAuthContext.TenantId, serverAuthContext.PrincipalId, after ?? 0))
        {
            var safe = await delivery.ProjectAsync(value, serverAuthContext, consumerId, context.RequestAborted).ConfigureAwait(false);
            if (safe is not null)
                projected.Add(safe);
        }
        return Results.Ok(projected);
    }

    private static object SessionDto(NavigatorSession session) => new
    {
        sessionId = session.Id,
        tenantId = session.Tenant,
        principalId = session.Principal,
        state = ToKebabCase(session.State.ToString())
    };

    private static IResult ExecutionOk(NavigatorExecutionReceipt receipt, CommandGrant grant) => Results.Ok(new
    {
        receipt = new
        {
            receiptId = receipt.ReceiptId,
            commandId = receipt.CommandId,
            sessionId = receipt.SessionId,
            principalId = receipt.PrincipalId,
            tenantId = receipt.TenantId,
            argumentsHash = receipt.ArgumentsHash,
            outcome = receipt.Outcome,
            issuedAt = receipt.IssuedAt
        },
        grant = new
        {
            commandId = grant.CommandId,
            sessionId = grant.NavigatorSessionId,
            principalId = grant.Principal,
            tenantId = grant.Tenant,
            targetId = grant.TargetId,
            action = ToKebabCase(grant.Action.ToString()),
            argumentsHash = grant.ArgsHash,
            expiresAt = grant.ExpiresAt
        }
    });

    private static IResult ExecutionOk(NavigatorExecutionReceipt receipt, NavigatorCommand command, DateTimeOffset expiresAt) => Results.Ok(new
    {
        receipt = new
        {
            receiptId = receipt.ReceiptId,
            commandId = receipt.CommandId,
            sessionId = receipt.SessionId,
            principalId = receipt.PrincipalId,
            tenantId = receipt.TenantId,
            argumentsHash = receipt.ArgumentsHash,
            outcome = receipt.Outcome,
            issuedAt = receipt.IssuedAt
        },
        grant = new
        {
            commandId = command.CommandId,
            sessionId = receipt.SessionId,
            principalId = receipt.PrincipalId,
            tenantId = receipt.TenantId,
            targetId = command.TargetId,
            action = ToKebabCase(command.Action.ToString()),
            argumentsHash = receipt.ArgumentsHash,
            expiresAt
        }
    });

    private static void AppendSafeEvent(INavigatorSessionStore store, string sessionId, string tenant, string principal,
        string type, DateTimeOffset occurredAt, IReadOnlyDictionary<string, string> metadata)
    {
        var sequence = store.NextEventSequence(sessionId, tenant, principal);
        var evt = new NavigatorEvent(
            Ulid.NewUlid().ToString(),
            type,
            sessionId,
            null,
            sequence,
            null,
            occurredAt,
            metadata);
        _ = store.AppendEvent(sessionId, tenant, principal, evt);
    }

    private static string SafeMeta(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;
        var sanitized = value.Replace("<", string.Empty, StringComparison.Ordinal).Replace(">", string.Empty, StringComparison.Ordinal);
        return sanitized.Length >= 40 ? sanitized[..32] : sanitized;
    }

    private static HashSet<string> Capabilities(HttpContext context) =>
        context.User.FindAll("capability").Select(claim => claim.Value).ToHashSet(StringComparer.Ordinal);

    private static bool Identity(HttpContext context, out string tenant, out string principal)
    {
        tenant = context.User.FindFirstValue("tenant_id") ?? "";
        principal = context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? context.User.FindFirstValue("sub") ?? "";
        return IsUlid(tenant) && IsUlid(principal);
    }
    private static bool IsUlid(string value)
    {
        try
        { _ = Ulid.Parse(value); return true; }
        catch (FormatException) { return false; }
    }
    private static IResult Forbidden() => Results.Problem(statusCode: 403, title: "The authenticated identity is missing required tenant or subject claims.");

    private static string ToKebabCase(string value) => System.Text.RegularExpressions.Regex.Replace(
        value, "(?<!^)([A-Z])", "-$1").ToLowerInvariant();
}

public sealed record CreateSessionRequest(string ClientInstance, string RouteId);
public sealed record CommandRequest(NavigatorCommand Command);
public sealed record ApprovalRequest(string CommandId, string ArgsHash);
