using Microsoft.Extensions.Configuration;

namespace OpenConnect.Docs.Cloud;

/// <summary>
/// Idempotent first-party host provisioning coordinator. When
/// <c>OpenConnect:Assistant:HostAccess:Enabled</c> is true it provisions the reserved
/// platform identity rows and then entitles the platform tenant to every catalog
/// capability directly through the canonical entitlement and availability stores.
/// Unlike the local operator bootstrap, host access is not gated by
/// <c>OpenConnect:Cloud:Bootstrap:EntitleAllCapabilities</c>: enabling host access
/// always entitles the platform tenant to the full catalog. The operator deployment
/// guard still limits runtime access to actually-deployed capabilities. Both steps
/// are idempotent and every entitlement write is audited.
/// </summary>
public sealed class CloudHostAccessProvisioning(
    IHostAccessIdentityStore identity,
    ICloudCapabilityReader reader,
    ICloudCapabilityAvailabilityStore availability,
    ICloudDeploymentStore deployments,
    ICloudEntitlementAdministrationStore entitlements,
    ICloudBootstrapAuditStore audit,
    IConfiguration configuration,
    ILogger<CloudHostAccessProvisioning> logger)
{
    public const string EnabledKey = "OpenConnect:Assistant:HostAccess:Enabled";

    public async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        if (!configuration.GetValue<bool>(EnabledKey))
            return;
        HostAccessIdentities.AssertReserved();

        var identityResult = await identity.ReconcileAsync(cancellationToken);
        if (identityResult.Applied)
            logger.LogInformation("Host access provisioning applied {ChangeCount} change(s): {Actions}.",
                identityResult.Actions.Count, identityResult.Actions);

        // Entitle the platform tenant to every catalog capability. The operator
        // deployment guard still limits runtime access to actually-deployed capabilities.
        var actor = HostAccessIdentities.HostSubject;
        var traceId = Guid.NewGuid().ToString("N");
        var catalog = await reader.GetCatalogAsync(cancellationToken);
        var availabilityChanges = 0;
        var entitlementChanges = 0;
        foreach (var capability in catalog)
        {
            if (await EnsureAvailableAsync(actor, traceId, capability.Id, cancellationToken))
                availabilityChanges++;
            if (await EnsureEntitledAsync(actor, traceId, capability.Id, cancellationToken))
                entitlementChanges++;
        }

        logger.LogInformation(
            "Host access entitlement seed completed with {AvailabilityChanges} availability and {EntitlementChanges} entitlement change(s).",
            availabilityChanges, entitlementChanges);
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

    private async Task<bool> EnsureEntitledAsync(CloudSubject actor, string traceId, string capabilityId, CancellationToken cancellationToken)
    {
        var tenantId = HostAccessIdentities.PlatformTenantId;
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
