using Microsoft.Extensions.Configuration;

namespace OpenConnect.Docs.Cloud;

public sealed record CloudLocalCapabilityBootstrapOutcome(int AvailabilityChanges, int EntitlementChanges)
{
    public static CloudLocalCapabilityBootstrapOutcome Empty { get; } = new(0, 0);

    public bool Applied => AvailabilityChanges > 0 || EntitlementChanges > 0;
}

/// <summary>Persists the seed-only audit event for each capability entitlement the bootstrap grants.</summary>
public interface ICloudBootstrapAuditStore
{
    Task RecordAsync(CloudSubject actor, string traceId, Guid tenantId, string capabilityId, string outcome, CancellationToken cancellationToken);
}

/// <summary>
/// Config-gated bootstrap seed that entitles the local bootstrap organization to every catalog
/// capability. It reconciles through the same availability and entitlement stores the operator
/// uses, so it never invents a second source of truth and never bypasses the runtime
/// availability or entitlement gates. Repeated runs are a no-op once the desired state is reached.
/// </summary>
public sealed class CloudLocalCapabilityBootstrap(
    ICloudCapabilityReader reader,
    ICloudCapabilityAvailabilityStore availability,
    ICloudDeploymentStore deployments,
    ICloudEntitlementAdministrationStore entitlements,
    ICloudBootstrapAuditStore audit,
    IConfiguration configuration,
    ILogger<CloudLocalCapabilityBootstrap> logger)
{
    public const string EntitleAllKey = "OpenConnect:Cloud:Bootstrap:EntitleAllCapabilities";
    private const string SeedSubjectId = "local-entitle-all";

    public async Task<CloudLocalCapabilityBootstrapOutcome> ReconcileAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        if (tenantId == Guid.Empty || !configuration.GetValue<bool>(EntitleAllKey))
            return CloudLocalCapabilityBootstrapOutcome.Empty;

        var catalog = await reader.GetCatalogAsync(cancellationToken);
        var actor = new CloudSubject(CloudLocalIdentityIssuer.BootstrapIssuer, SeedSubjectId);
        var traceId = Guid.NewGuid().ToString("N");
        var availabilityChanges = 0;
        var entitlementChanges = 0;

        foreach (var capability in catalog)
        {
            if (await EnsureAvailableAsync(actor, traceId, capability.Id, cancellationToken))
                availabilityChanges++;
            if (await EnsureEntitledAsync(actor, traceId, tenantId, capability.Id, cancellationToken))
                entitlementChanges++;
        }

        logger.LogInformation(
            "Local capability entitlement seed completed with {AvailabilityChanges} availability and {EntitlementChanges} entitlement change(s).",
            availabilityChanges, entitlementChanges);

        return new CloudLocalCapabilityBootstrapOutcome(availabilityChanges, entitlementChanges);
    }

    private async Task<bool> EnsureAvailableAsync(CloudSubject actor, string traceId, string capabilityId, CancellationToken cancellationToken)
    {
        var current = await availability.GetAsync(capabilityId, cancellationToken);
        // A missing revision row means the capability cannot be reconciled through the canonical
        // store; skip rather than invent a revision. Already available means no write.
        if (current is null || string.Equals(current.Availability, "available", StringComparison.Ordinal))
            return false;
        // Mirror the store's own "deployment_required" precondition before writing: a capability
        // can only be declared "available" while it has an enabled worker deployment. Skipping
        // here keeps the store from refusing the write and emitting a
        // "catalog.availability.changed | deployment_required" audit row on every reconcile.
        if (!await HasEnabledDeploymentAsync(capabilityId, cancellationToken))
            return false;
        var result = await availability.PutAsync(actor, traceId, capabilityId, "available", current.Revision, cancellationToken);
        return result.Status == "succeeded";
    }

    private async Task<bool> HasEnabledDeploymentAsync(string capabilityId, CancellationToken cancellationToken)
    {
        // Same predicate the availability store's guard uses: at least one enabled worker
        // deployment for the capability. A capability has a bounded number of deployments, so a
        // single page is sufficient; check the Enabled flag rather than re-deriving a divergent rule.
        var page = await deployments.ListAsync(capabilityId, 0, 100, cancellationToken);
        return page.Any(deployment => deployment.Enabled);
    }

    private async Task<bool> EnsureEntitledAsync(CloudSubject actor, string traceId, Guid tenantId, string capabilityId, CancellationToken cancellationToken)
    {
        var current = await entitlements.GetAsync(tenantId, capabilityId, cancellationToken);
        // Desired state: a permanent, non-expiring entitlement. Already granted means no write.
        if (current is { PlanGranted: true, ExpiresAt: null })
            return false;
        // Reuse the store's revision guard: create with 0, update with the observed revision.
        // Never lower a revision; a mismatch surfaces as "conflict" and is left unchanged.
        var revision = current?.Revision ?? 0;
        var result = await entitlements.PutAsync(actor, traceId, tenantId, capabilityId,
            new CloudEntitlementChange(true, null), revision, cancellationToken);
        if (result.Status != "succeeded")
            return false;
        await audit.RecordAsync(actor, traceId, tenantId, capabilityId, "succeeded", cancellationToken);
        return true;
    }
}
