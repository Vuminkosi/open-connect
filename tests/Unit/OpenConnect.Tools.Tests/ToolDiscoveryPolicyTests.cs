using System.Text.Json;
using OpenConnect.Abstractions;
using OpenConnect.Tools;
using Xunit;

namespace OpenConnect.Tools.Tests;

/// <summary>
/// Verifies bounded tool discovery (OC2-D-TOOLS-004) and policy-filtered tool descriptions (OC2-D-TOOLS-005).
/// </summary>
public sealed class ToolDiscoveryPolicyTests
{
    private static readonly AgentId LeadAgent = new("lead");
    private static readonly AgentId WorkerAgent = new("worker");
    private static readonly ToolId PublicTool = new("public_query");
    private static readonly ToolId AdminTool = new("admin_reset");
    private static readonly ToolId WorkerOnlyTool = new("worker_compute");

    private static readonly PrincipalId UserPrincipal = new(Ulid.NewUlid());
    private static readonly PrincipalId AdminPrincipal = new(Ulid.NewUlid());
    private static readonly TenantId TenantA = new(Ulid.NewUlid());
    private static readonly TenantId TenantB = new(Ulid.NewUlid());
    private static readonly TaskId Task1 = new(Ulid.NewUlid());

    private const string Schema = """{"type":"object"}""";

    [Fact]
    public async Task DiscoverAsync_Intersects_AgentAllowlist_And_PolicyGrants()
    {
        var auth = new ToolAuthorizationService(new ScopedPolicy());
        var catalog = new ToolCatalog(auth);

        catalog.Register(new ToolRegistration(new ToolDescriptor(PublicTool, "PublicQuery", LeadAgent), Schema, (_, _) => default), [LeadAgent, WorkerAgent]);
        catalog.Register(new ToolRegistration(new ToolDescriptor(AdminTool, "AdminReset", LeadAgent), Schema, (_, _) => default), [LeadAgent]);
        catalog.Register(new ToolRegistration(new ToolDescriptor(WorkerOnlyTool, "WorkerCompute", WorkerAgent), Schema, (_, _) => default), [WorkerAgent]);

        // Case 1: Lead agent with standard user in Tenant A -> only PublicTool (AdminTool requires AdminPrincipal)
        var discoveredLeadUser = await catalog.DiscoverAsync(LeadAgent, UserPrincipal, TenantA, Task1);
        Assert.Single(discoveredLeadUser);
        Assert.Equal(PublicTool, discoveredLeadUser[0].Id);

        // Case 2: Lead agent with admin in Tenant A -> PublicTool + AdminTool
        var discoveredLeadAdmin = await catalog.DiscoverAsync(LeadAgent, AdminPrincipal, TenantA, Task1);
        Assert.Equal(2, discoveredLeadAdmin.Count);
        Assert.Contains(discoveredLeadAdmin, t => t.Id == PublicTool);
        Assert.Contains(discoveredLeadAdmin, t => t.Id == AdminTool);

        // Case 3: Worker agent with standard user in Tenant A -> shared PublicTool (allowlisted) + WorkerOnlyTool
        var discoveredWorkerUser = await catalog.DiscoverAsync(WorkerAgent, UserPrincipal, TenantA, Task1);
        Assert.Equal(2, discoveredWorkerUser.Count);
        Assert.Contains(discoveredWorkerUser, t => t.Id == PublicTool);
        Assert.Contains(discoveredWorkerUser, t => t.Id == WorkerOnlyTool);
        Assert.DoesNotContain(discoveredWorkerUser, t => t.Id == AdminTool); // Not allowlisted for WorkerAgent

        // Case 4: Cross-tenant isolation (Tenant B policy blocks all)
        var discoveredTenantB = await catalog.DiscoverAsync(LeadAgent, AdminPrincipal, TenantB, Task1);
        Assert.Empty(discoveredTenantB);
    }

    [Fact]
    public async Task SharedTool_AllowlistedNonOwner_CanDiscoverAndInvoke_WithPolicyAndApprovalEnforced()
    {
        var auth = new ToolAuthorizationService(new ScopedPolicy());
        var catalog = new ToolCatalog(auth);
        var broker = new ToolBroker(catalog, auth);
        var invoked = 0;

        catalog.Register(
            new ToolRegistration(
                new ToolDescriptor(PublicTool, "PublicQuery", LeadAgent),
                Schema,
                (_, _) => { invoked++; return ValueTask.FromResult(JsonDocument.Parse("""{"ok":true}""").RootElement.Clone()); },
                RequiresApproval: true),
            [LeadAgent, WorkerAgent]);

        // Non-owner WorkerAgent is in allowedAgents -> can discover
        var discovered = await catalog.DiscoverAsync(WorkerAgent, UserPrincipal, TenantA, Task1);
        Assert.Single(discovered);
        Assert.Equal(PublicTool, discovered[0].Id);

        var workerRequest = new ToolAccessRequest(WorkerAgent, PublicTool, UserPrincipal, TenantA, Task1);
        using var args = JsonDocument.Parse("{}");

        // Approval is still required for the non-owner agent
        var approvalMissing = await Assert.ThrowsAsync<ToolAuthorizationException>(async () =>
            await broker.InvokeAsync(workerRequest, args.RootElement));
        Assert.Equal(ErrorCodes.ApprovalRequired, approvalMissing.ErrorCode);

        // Approval bound to LeadAgent cannot be used by WorkerAgent
        var leadApproval = auth.CreateApproval(
            new ToolAccessRequest(LeadAgent, PublicTool, UserPrincipal, TenantA, Task1),
            args.RootElement,
            TimeSpan.FromMinutes(1));
        var wrongAgent = await Assert.ThrowsAsync<ToolAuthorizationException>(async () =>
            await broker.InvokeAsync(workerRequest, args.RootElement, leadApproval));
        Assert.Equal(ErrorCodes.ApprovalRequired, wrongAgent.ErrorCode);

        // Policy denial still blocks non-owner agent in TenantB
        var tenantBRequest = new ToolAccessRequest(WorkerAgent, PublicTool, UserPrincipal, TenantB, Task1);
        var tenantBApproval = auth.CreateApproval(tenantBRequest, args.RootElement, TimeSpan.FromMinutes(1));
        var policyDenied = await Assert.ThrowsAsync<ToolAuthorizationException>(async () =>
            await broker.InvokeAsync(tenantBRequest, args.RootElement, tenantBApproval));
        Assert.Equal(ErrorCodes.ToolNotAllowed, policyDenied.ErrorCode);

        // Valid per-agent approval succeeds
        var workerApproval = auth.CreateApproval(workerRequest, args.RootElement, TimeSpan.FromMinutes(1));
        var result = await broker.InvokeAsync(workerRequest, args.RootElement, workerApproval);
        Assert.True(result.GetProperty("ok").GetBoolean());
        Assert.Equal(1, invoked);

        // Unlisted third agent cannot discover or invoke
        var unlistedAgent = new AgentId("observer");
        Assert.Empty(await catalog.DiscoverAsync(unlistedAgent, AdminPrincipal, TenantA, Task1));
        var unlistedRequest = new ToolAccessRequest(unlistedAgent, PublicTool, AdminPrincipal, TenantA, Task1);
        var unlistedEx = await Assert.ThrowsAsync<ToolAuthorizationException>(async () =>
            await broker.InvokeAsync(unlistedRequest, args.RootElement));
        Assert.Equal(ErrorCodes.ToolNotAllowed, unlistedEx.ErrorCode);
    }

    [Fact]
    public async Task OwnerOmittedFromAllowedAgents_CannotDiscoverOrInvoke_FailClosed()
    {
        var auth = new ToolAuthorizationService(new ScopedPolicy());
        var catalog = new ToolCatalog(auth);
        var broker = new ToolBroker(catalog, auth);
        var invoked = 0;

        // Owner is LeadAgent, but only WorkerAgent is allowlisted.
        catalog.Register(
            new ToolRegistration(
                new ToolDescriptor(PublicTool, "PublicQuery", LeadAgent),
                Schema,
                (_, _) => { invoked++; return ValueTask.FromResult(JsonDocument.Parse("""{"ok":true}""").RootElement.Clone()); }),
            [WorkerAgent]);

        // Owner LeadAgent is NOT implicitly allowlisted
        Assert.Empty(catalog.GetForAgent(LeadAgent));
        Assert.Empty(await catalog.DiscoverAsync(LeadAgent, AdminPrincipal, TenantA, Task1));

        using var args = JsonDocument.Parse("{}");
        var ownerRequest = new ToolAccessRequest(LeadAgent, PublicTool, AdminPrincipal, TenantA, Task1);
        var ex = await Assert.ThrowsAsync<ToolAuthorizationException>(async () =>
            await broker.InvokeAsync(ownerRequest, args.RootElement));
        Assert.Equal(ErrorCodes.ToolNotAllowed, ex.ErrorCode);
        Assert.Equal(0, invoked);

        // Allowlisted WorkerAgent can discover and invoke
        Assert.Single(await catalog.DiscoverAsync(WorkerAgent, UserPrincipal, TenantA, Task1));
        var workerResult = await broker.InvokeAsync(
            new ToolAccessRequest(WorkerAgent, PublicTool, UserPrincipal, TenantA, Task1),
            args.RootElement);
        Assert.True(workerResult.GetProperty("ok").GetBoolean());
        Assert.Equal(1, invoked);
    }

    [Fact]
    public async Task DiscoverAsync_Redacts_Untrusted_Or_Denied_Tool_Descriptions()
    {
        var auth = new ToolAuthorizationService(new ScopedPolicy());
        var catalog = new ToolCatalog(auth);

        catalog.Register(new ToolRegistration(new ToolDescriptor(AdminTool, "SuperSecretInternalToolDescription", LeadAgent), Schema, (_, _) => default), [LeadAgent]);

        // Standard user cannot see the admin tool description in discovered list
        var userTools = await catalog.DiscoverAsync(LeadAgent, UserPrincipal, TenantA, Task1);
        Assert.Empty(userTools);
        Assert.DoesNotContain(userTools, t => t.Name.Contains("SuperSecret", StringComparison.Ordinal));

        // Legacy unfiltered GetAuthorized returns empty array fail-closed
        var legacy = catalog.GetAuthorized(LeadAgent, AdminPrincipal, TenantA);
        Assert.Empty(legacy);
    }

    private sealed class ScopedPolicy : IToolAccessPolicy
    {
        public ValueTask<bool> IsAllowedAsync(ToolAccessRequest request, CancellationToken cancellationToken)
        {
            // Tenant B is disabled
            if (request.TenantId == TenantB)
                return ValueTask.FromResult(false);

            // AdminTool only for AdminPrincipal
            if (request.ToolId == AdminTool && request.PrincipalId != AdminPrincipal)
                return ValueTask.FromResult(false);

            return ValueTask.FromResult(true);
        }
    }
}
