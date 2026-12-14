using System.Collections.Concurrent;
using System.Text.Json;
using OpenConnect.Abstractions;

namespace OpenConnect.Tools;

/// <summary>Executable tool metadata registered by the trusted host.</summary>
public sealed record ToolRegistration(ToolDescriptor Descriptor, string JsonSchema, Func<JsonElement, CancellationToken, ValueTask<JsonElement>> InvokeAsync, bool RequiresApproval = false);

/// <summary>Thread-safe tool registry; discovery is always intersected with host policy.</summary>
public sealed class ToolCatalog(ToolAuthorizationService authorization) : IToolCatalog, IToolDiscovery
{
    private readonly ConcurrentDictionary<ToolId, ToolRegistration> _tools = new();
    private readonly ConcurrentDictionary<AgentId, ConcurrentDictionary<ToolId, byte>> _agentAllowLists = new();

    /// <summary>
    /// Registers an executable tool and allowlists it for the exact set of agents in <paramref name="allowedAgents"/>.
    /// </summary>
    /// <remarks>
    /// Shared tools are supported: any agent listed in <paramref name="allowedAgents"/> may discover and invoke
    /// the tool (subject to <see cref="IToolAccessPolicy"/>, schema validation, and per-agent <see cref="ToolApproval"/>).
    /// <see cref="ToolDescriptor.AgentId"/> identifies the declaring owner only and is not implicitly allowlisted;
    /// omitting the owner from <paramref name="allowedAgents"/> denies the owner access (fail-closed).
    /// </remarks>
    public void Register(ToolRegistration registration, IEnumerable<AgentId> allowedAgents)
    {
        ArgumentNullException.ThrowIfNull(registration);
        ArgumentNullException.ThrowIfNull(allowedAgents);
        ValidateToolId(registration.Descriptor.Id);
        ValidateSchema(registration.JsonSchema);
        if (!_tools.TryAdd(registration.Descriptor.Id, registration))
            throw new InvalidOperationException($"Tool '{registration.Descriptor.Id.Value}' is already registered.");
        foreach (var agent in allowedAgents)
            _agentAllowLists.GetOrAdd(agent, _ => new ConcurrentDictionary<ToolId, byte>())[registration.Descriptor.Id] = 0;
    }

    private static void ValidateToolId(ToolId toolId)
    {
        var value = toolId.Value;
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("Tool ID is required.", nameof(toolId));
        if (value.Contains("..", StringComparison.Ordinal) ||
            value.Contains('/', StringComparison.Ordinal) ||
            value.Contains('\\', StringComparison.Ordinal) ||
            value.Contains('\0', StringComparison.Ordinal) ||
            value.Contains("<script", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Hostile or malformed tool ID rejected: '{value}'.", nameof(toolId));
        }
    }

    public ToolDescriptor? Get(ToolId toolId) => _tools.TryGetValue(toolId, out var tool) ? tool.Descriptor : null;

    /// <summary>
    /// Returns all tools explicitly allowlisted for <paramref name="agentId"/> via <see cref="Register"/>,
    /// including shared tools whose <see cref="ToolDescriptor.AgentId"/> names another declaring owner.
    /// </summary>
    public IReadOnlyList<ToolDescriptor> GetForAgent(AgentId agentId)
    {
        if (!_agentAllowLists.TryGetValue(agentId, out var list))
            return Array.Empty<ToolDescriptor>();
        return _tools.Values
            .Where(t => list.ContainsKey(t.Descriptor.Id))
            .Select(t => t.Descriptor)
            .OrderBy(t => t.Id.Value, StringComparer.Ordinal)
            .ToArray();
    }

    public IReadOnlyList<ToolDescriptor> GetAuthorized(AgentId agentId, PrincipalId principal, TenantId tenant) =>
        Array.Empty<ToolDescriptor>(); // Fail closed: this legacy contract omits TaskId and async policy evaluation.

    public async ValueTask<IReadOnlyList<ToolDescriptor>> DiscoverAsync(AgentId agent, PrincipalId principal, TenantId tenant,
        TaskId task, CancellationToken cancellationToken = default)
    {
        var results = new List<ToolDescriptor>();
        foreach (var tool in GetForAgent(agent))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await authorization.IsAllowedAsync(new(agent, tool.Id, principal, tenant, task), cancellationToken).ConfigureAwait(false))
                results.Add(tool);
        }
        return results;
    }

    internal bool TryGetRegistration(ToolId id, out ToolRegistration registration) => _tools.TryGetValue(id, out registration!);

    internal bool IsAllowedForAgent(AgentId agentId, ToolId toolId) =>
        _agentAllowLists.TryGetValue(agentId, out var list) && list.ContainsKey(toolId);

    internal static void ValidateSchema(string schema) => ToolSchemaValidator.ValidateSchema(schema);
}
