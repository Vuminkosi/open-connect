using System.Security.Claims;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Persistence;
using OpenConnect.Docs.AssistantHost.LiveUI;
using OpenConnect.Hosting.AspNetCore;
using OpenConnect.LiveUI;
using OpenConnect.LiveUI.Agents;
using OpenConnect.LiveUI.Inference;
using OpenConnect.Privacy;
using Xunit;

namespace OpenConnect.Docs.AssistantHost.Tests;

public sealed class LiveUIPlannerCloudAndReceiptTests
{
    [Fact]
    public async Task DocumentationLiveUIPlanner_AcceptsCloudProviderAndDurableSession()
    {
        var tenantId = new TenantId(Ulid.NewUlid());
        var principalId = new PrincipalId(Ulid.NewUlid());
        var sessionId = new SessionId(Ulid.NewUlid());
        var durableSessionStore = new StubSessionStore(new OpenConnect.Abstractions.Persistence.SessionRecord(sessionId, tenantId, principalId, 1));
        var inMemorySessions = new InMemorySessionStore(); // Empty (simulates cold memory after restart)
        var firewall = new PassthroughPrivacyFirewall();
        var worker = new CloudStubPlanner();
        var planner = new DocumentationLiveUIPlanner(inMemorySessions, firewall, worker, durableSessionStore);

        var request = new LiveUIInferenceRequest(
            Intent: "Open getting started guide",
            SessionId: sessionId.Value.ToString(),
            RouteId: "documentation-v1-getting-started",
            SchemaVersion: LiveUISchema.CurrentVersion,
            ManifestHash: "sha256:abcdef0123456789",
            Capabilities: [new LiveUIInferenceCapability("nav-getting-started", ["Navigate"]) { Label = "Getting Started" }]);
        var envelope = new GatewayLiveUIInferenceRequest(Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("N"), request);
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("tenant_id", tenantId.Value.ToString()),
            new Claim(ClaimTypes.NameIdentifier, principalId.Value.ToString()),
        ], "test"));

        var result = await planner.GenerateAsync(envelope, principal, CancellationToken.None);
        Assert.Equal(200, result.Status);
        Assert.NotNull(result.Response);
        Assert.Equal(LiveUIInferenceProviderKind.Gateway, result.Response!.Result.Provider);
    }

    [Fact]
    public async Task LiveUIClientAgentToolFactory_RejectsMismatchedInnerReceiptBinding()
    {
        var sessionId = new SessionId(Ulid.NewUlid());
        var broker = new MismatchedTargetReceiptBroker();
        var tools = LiveUIClientAgentToolFactory.CreateTools(broker, sessionId, TimeSpan.FromSeconds(5));
        var highlightTool = Assert.IsAssignableFrom<AIFunction>(tools.Single(t => t.Name == "liveui_highlight"));

        var raw = await highlightTool.InvokeAsync(new AIFunctionArguments
        {
            ["targetId"] = "expected-target"
        });
        var element = Assert.IsType<JsonElement>(raw);
        Assert.Equal("Uncertain", element.GetProperty("outcome").GetString());
        Assert.Equal("client_response_invalid", element.GetProperty("error").GetString());
        Assert.False(element.GetProperty("retrySafe").GetBoolean());
    }

    [Fact]
    public async Task LiveUIClientAgentToolFactory_RejectsDuplicateReceiptProperties()
    {
        var tools = LiveUIClientAgentToolFactory.CreateTools(new DuplicateReceiptBroker(), new SessionId(Ulid.NewUlid()), TimeSpan.FromSeconds(5));
        var highlightTool = Assert.IsAssignableFrom<AIFunction>(tools.Single(t => t.Name == "liveui_highlight"));
        var raw = await highlightTool.InvokeAsync(new AIFunctionArguments { ["targetId"] = "expected-target" });
        var element = Assert.IsType<JsonElement>(raw);
        Assert.Equal("Uncertain", element.GetProperty("outcome").GetString());
        Assert.Equal("client_response_invalid", element.GetProperty("error").GetString());
    }

    private sealed class StubSessionStore(OpenConnect.Abstractions.Persistence.SessionRecord record) : ISessionStore
    {
        public Task<OpenConnect.Abstractions.Persistence.SessionRecord?> GetAsync(SessionId sessionId, TenantId tenantId, PrincipalId principalId, CancellationToken ct = default) =>
            Task.FromResult(sessionId == record.Id && tenantId == record.TenantId && principalId == record.PrincipalId ? record : null);

        public Task<OpenConnect.Abstractions.Persistence.SessionRecord> UpsertAsync(OpenConnect.Abstractions.Persistence.SessionRecord r, CancellationToken ct = default) =>
            Task.FromResult(r);
    }

    private sealed class CloudStubPlanner : IDocumentationWorkerPlanner
    {
        public Task<LiveUIInferenceAvailability> GetAvailabilityAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new LiveUIInferenceAvailability(LiveUIInferenceProviderKind.Gateway, LiveUIInferenceAvailabilityStatus.Available));

        public Task<LiveUIInferenceResult> GenerateAsync(LiveUIInferenceRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new LiveUIInferenceResult(LiveUIInferenceProviderKind.Gateway, null, "no_action"));
    }

    private sealed class PassthroughPrivacyFirewall : IPrivacyFirewall
    {
        public bool Enabled => true;
        public ValueTask<EgressDecision> EvaluateAsync(string content, EgressContext context, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new EgressDecision(true, content, [], SecurityPolicyAction.Allow, "test"));
    }

    private sealed class MismatchedTargetReceiptBroker : IClientInteractionBroker
    {
        public Task<ClientInteractionResponse?> RequestAsync(SessionId sessionId, ClientInteractionRequest request, string expectedResultKind, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            var payload = JsonSerializer.Serialize(new
            {
                outcome = "Completed",
                postconditionVerified = true,
                correlationId = request.CorrelationId,
                operation = request.Operation,
                targetId = "forged-different-target"
            });
            return Task.FromResult<ClientInteractionResponse?>(new ClientInteractionResponse(request.CorrelationId, expectedResultKind, payload));
        }
    }

    private sealed class DuplicateReceiptBroker : IClientInteractionBroker
    {
        public Task<ClientInteractionResponse?> RequestAsync(SessionId sessionId, ClientInteractionRequest request, string expectedResultKind, TimeSpan timeout, CancellationToken cancellationToken = default) =>
            Task.FromResult<ClientInteractionResponse?>(new ClientInteractionResponse(request.CorrelationId, expectedResultKind,
                "{\"outcome\":\"Completed\",\"postconditionVerified\":true,\"code\":\"first\",\"code\":\"second\"}"));
    }
}
