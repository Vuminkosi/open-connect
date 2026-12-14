using Microsoft.Extensions.DependencyInjection;
using OpenConnect.Abstractions;
using Xunit;

namespace OpenConnect.Core.Tests;

public sealed class AddOpenConnectToolTests
{
    private sealed class SampleTool;
    private sealed class OtherTool;

    [Fact]
    public void AddOpenConnectTool_defaults_owner_to_lead_and_fails_closed_for_GetAuthorized()
    {
        var services = new ServiceCollection();
        services.AddOpenConnectTool<SampleTool>("docs.search");

        using var provider = services.BuildServiceProvider();
        var catalog = provider.GetRequiredService<IToolCatalog>();

        var descriptor = catalog.Get(new ToolId("docs.search"));
        Assert.NotNull(descriptor);
        Assert.Equal(OpenConnectLeadAgent.Definition.Id, descriptor.AgentId);
        Assert.Equal(nameof(SampleTool), descriptor.Name);

        // Default owner is "lead", not "default".
        Assert.Single(catalog.GetForAgent(OpenConnectLeadAgent.Definition.Id));
        Assert.Empty(catalog.GetForAgent(new AgentId("default")));

        // Descriptor-only registry has no per-principal policy, so GetAuthorized fails closed.
        Assert.Empty(catalog.GetAuthorized(OpenConnectLeadAgent.Definition.Id, new PrincipalId(Ulid.NewUlid()), new TenantId(Ulid.NewUlid())));

        using var scope = provider.CreateScope();
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<SampleTool>());
    }

    [Fact]
    public void AddOpenConnectTool_throws_on_duplicate_tool_id_same_or_different_agent()
    {
        var services = new ServiceCollection();
        services.AddOpenConnectTool<SampleTool>("docs.search", new AgentId("lead"));

        var ex = Assert.Throws<InvalidOperationException>(() =>
            services.AddOpenConnectTool<OtherTool>("docs.search", new AgentId("researcher")));

        Assert.Contains("docs.search", ex.Message, StringComparison.Ordinal);

        // First registration remains intact.
        using var provider = services.BuildServiceProvider();
        var descriptor = provider.GetRequiredService<IToolCatalog>().Get(new ToolId("docs.search"));
        Assert.NotNull(descriptor);
        Assert.Equal(new AgentId("lead"), descriptor.AgentId);
        Assert.Equal(nameof(SampleTool), descriptor.Name);
    }

    [Fact]
    public void AddOpenConnectTool_throws_when_a_different_IToolCatalog_is_already_registered()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IToolCatalog, CustomToolCatalog>();

        var ex = Assert.Throws<InvalidOperationException>(() =>
            services.AddOpenConnectTool<SampleTool>("docs.search"));

        Assert.Contains("IToolCatalog", ex.Message, StringComparison.Ordinal);
    }

    private sealed class CustomToolCatalog : IToolCatalog
    {
        public ToolDescriptor? Get(ToolId toolId) => null;
        public IReadOnlyList<ToolDescriptor> GetForAgent(AgentId agentId) => Array.Empty<ToolDescriptor>();
        public IReadOnlyList<ToolDescriptor> GetAuthorized(AgentId agentId, PrincipalId principal, TenantId tenant) => Array.Empty<ToolDescriptor>();
    }
}
