using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using OpenConnect.Abstractions;
using OpenConnect.Hosting.AspNetCore;
using OpenConnect.Privacy;
using Xunit;

namespace OpenConnect.Hosting.AspNetCore.Tests;

public sealed class SessionEventTicketAndErrorCodeTests
{
    private static HttpContext CreateContext(IServiceProvider services, ClaimsPrincipal? user = null)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = services,
            Response = { Body = new MemoryStream() },
        };
        if (user is not null)
            context.User = user;
        return context;
    }

    private static ClaimsPrincipal AuthenticatedPrincipal(Ulid tenantId, Ulid principalId) =>
        new(new ClaimsIdentity(
            [
                new Claim("tenant_id", tenantId.ToString()),
                new Claim(ClaimTypes.NameIdentifier, principalId.ToString()),
            ],
            authenticationType: "Bearer"));

    private static async Task<JsonDocument> ExecuteToJsonAsync(IResult result, HttpContext context)
    {
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        return await JsonDocument.ParseAsync(context.Response.Body);
    }

    [Fact]
    public async Task Ticket_endpoint_issues_single_use_ticket_and_stream_redeems_once()
    {
        var services = new ServiceCollection()
            .AddLogging()
            .BuildServiceProvider();
        var store = new InMemorySessionStore();
        var tenantId = Ulid.NewUlid();
        var principalId = Ulid.NewUlid();
        var session = store.Create(new TenantId(tenantId), new PrincipalId(principalId));
        var user = AuthenticatedPrincipal(tenantId, principalId);

        var issueCtx = CreateContext(services, user);
        var issueResult = await EndpointRouteBuilderExtensions.HandleCreateSessionEventTicketAsync(
            session.Id.Value.ToString(), issueCtx, store);
        using var issueDoc = await ExecuteToJsonAsync(issueResult, issueCtx);

        Assert.Equal(StatusCodes.Status201Created, issueCtx.Response.StatusCode);
        var ticket = issueDoc.RootElement.GetProperty("ticket").GetString();
        Assert.False(string.IsNullOrWhiteSpace(ticket));
        Assert.True(issueDoc.RootElement.TryGetProperty("expiresAt", out _));

        // First redemption on an unauthenticated HttpContext restores the principal and reaches WebSocket upgrade check (400 on non-WS).
        var firstCtx = CreateContext(services);
        firstCtx.Request.QueryString = new QueryString($"?afterSequence=0&ticket={Uri.EscapeDataString(ticket!)}");
        await EndpointRouteBuilderExtensions.HandleStreamSessionEventsAsync(
            session.Id.Value.ToString(), firstCtx, store);
        Assert.Equal(StatusCodes.Status400BadRequest, firstCtx.Response.StatusCode);
        Assert.Equal(tenantId.ToString(), firstCtx.User.FindFirstValue("tenant_id"));

        // Second redemption of the same single-use ticket is rejected with 401.
        var replayCtx = CreateContext(services);
        replayCtx.Request.QueryString = new QueryString($"?afterSequence=0&ticket={Uri.EscapeDataString(ticket!)}");
        await EndpointRouteBuilderExtensions.HandleStreamSessionEventsAsync(
            session.Id.Value.ToString(), replayCtx, store);
        Assert.Equal(StatusCodes.Status401Unauthorized, replayCtx.Response.StatusCode);

        // Stream without ticket and without authenticated user is rejected with 401.
        var anonCtx = CreateContext(services);
        await EndpointRouteBuilderExtensions.HandleStreamSessionEventsAsync(
            session.Id.Value.ToString(), anonCtx, store);
        Assert.Equal(StatusCodes.Status401Unauthorized, anonCtx.Response.StatusCode);
    }

    [Fact]
    public async Task Missing_claims_403_problem_includes_forbidden_code()
    {
        var services = new ServiceCollection()
            .AddLogging()
            .BuildServiceProvider();
        var store = new InMemorySessionStore();
        var ctx = CreateContext(services, new ClaimsPrincipal(new ClaimsIdentity("Bearer")));

        var result = await EndpointRouteBuilderExtensions.HandleCreateSessionEventTicketAsync(
            Ulid.NewUlid().ToString(), ctx, store);
        using var doc = await ExecuteToJsonAsync(result, ctx);

        Assert.Equal(StatusCodes.Status403Forbidden, ctx.Response.StatusCode);
        Assert.Equal("forbidden", doc.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Privacy_blocked_403_problem_includes_privacy_blocked_code()
    {
        var gate = new BlockingEgressGate();
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IEgressGate>(gate)
            .BuildServiceProvider();
        var store = new InMemorySessionStore();
        var tenantId = Ulid.NewUlid();
        var principalId = Ulid.NewUlid();
        var session = store.Create(new TenantId(tenantId), new PrincipalId(principalId));
        var ctx = CreateContext(services, AuthenticatedPrincipal(tenantId, principalId));

        var response = new ClientInteractionResponse(
            Guid.NewGuid().ToString("D"), "page", "{\"text\":\"secret\"}")
        {
            ConnectionId = "conn-1",
        };
        var result = await EndpointRouteBuilderExtensions.HandlePostClientInteractionResponseAsync(
            session.Id.Value.ToString(), response, ctx, store);
        using var doc = await ExecuteToJsonAsync(result, ctx);

        Assert.Equal(StatusCodes.Status403Forbidden, ctx.Response.StatusCode);
        Assert.Equal("privacy_blocked", doc.RootElement.GetProperty("code").GetString());
    }

    private sealed class BlockingEgressGate : IEgressGate
    {
        public ValueTask<EgressDecision> EvaluateAsync(
            string content,
            EgressContext context,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new EgressDecision(
                Allowed: false,
                SanitizedContent: null,
                DetectedEntities: Array.Empty<EntitySpan>(),
                Action: SecurityPolicyAction.Block,
                Reason: "blocked_by_test"));
    }
}
