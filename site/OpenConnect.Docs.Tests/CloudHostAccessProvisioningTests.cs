using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenConnect.Docs.Cloud;
using Xunit;

namespace OpenConnect.Docs.Tests;

public sealed class CloudHostAccessProvisioningTests
{
    private static readonly string[] Catalog = ["inference.chat", "voice.synthesize", "translation.translate"];

    [Fact]
    public async Task FlagFalseProvisionsNothing()
    {
        var identity = new FakeIdentityStore();
        var entitlements = new FakeEntitlementStore();
        var provisioning = Create(identity, Catalog.Select(Capability).ToArray(), new FakeAvailabilityStore(),
            entitlements, new FakeAuditStore(), enabled: false);

        await provisioning.ReconcileAsync(CancellationToken.None);

        Assert.Equal(0, identity.Calls);
        Assert.Empty(entitlements.Puts);
        Assert.Empty(entitlements.Values);
    }

    [Fact]
    public async Task FlagTrueProvisionsIdentityAndEntitlesEveryCapability()
    {
        var identity = new FakeIdentityStore();
        var entitlements = new FakeEntitlementStore();
        var audit = new FakeAuditStore();
        var availability = new FakeAvailabilityStore();
        var provisioning = Create(identity, Catalog.Select(Capability).ToArray(), availability,
            entitlements, audit, enabled: true);

        await provisioning.ReconcileAsync(CancellationToken.None);

        Assert.Equal(1, identity.Calls);
        Assert.All(Catalog, id =>
        {
            var entitlement = entitlements.Values[(HostAccessIdentities.PlatformTenantId, id)];
            Assert.True(entitlement.PlanGranted);
            Assert.Null(entitlement.ExpiresAt);
            Assert.Equal(1, entitlement.Revision);
        });
        Assert.Equal(Catalog.Length, audit.Records.Count);
    }

    [Fact]
    public async Task CapabilitySeedRunsEvenWhenIdentityIsAlreadyProvisioned()
    {
        var identity = new FakeIdentityStore { Result = new HostAccessIdentityProvisioningResult(false, []) };
        var entitlements = new FakeEntitlementStore();
        var provisioning = Create(identity, Catalog.Select(Capability).ToArray(), new FakeAvailabilityStore(),
            entitlements, new FakeAuditStore(), enabled: true);

        await provisioning.ReconcileAsync(CancellationToken.None);

        Assert.Equal(1, identity.Calls);
        Assert.All(Catalog, id => Assert.True(entitlements.Values[(HostAccessIdentities.PlatformTenantId, id)].PlanGranted));
    }

    [Fact]
    public async Task HostAccessEntitlesRegardlessOfEntitleAllCapabilities()
    {
        // Host access must entitle the platform tenant to the full catalog when the
        // HostAccess:Enabled flag is true, independent of the local operator bootstrap's
        // EntitleAllCapabilities gate. The provisioning coordinator never reads that key.
        var identity = new FakeIdentityStore();
        var entitlements = new FakeEntitlementStore();
        var audit = new FakeAuditStore();
        var provisioning = new CloudHostAccessProvisioning(
            identity,
            new FakeReader(Catalog.Select(Capability).ToArray()),
            new FakeAvailabilityStore(),
            new FakeDeploymentStore(),
            entitlements,
            audit,
            Config((CloudHostAccessProvisioning.EnabledKey, true),
                (CloudLocalCapabilityBootstrap.EntitleAllKey, false)),
            NullLogger<CloudHostAccessProvisioning>.Instance);

        await provisioning.ReconcileAsync(CancellationToken.None);

        Assert.Equal(1, identity.Calls);
        Assert.All(Catalog, id =>
        {
            var entitlement = entitlements.Values[(HostAccessIdentities.PlatformTenantId, id)];
            Assert.True(entitlement.PlanGranted);
            Assert.Null(entitlement.ExpiresAt);
        });
        Assert.Equal(Catalog.Length, audit.Records.Count);
    }

    [Fact]
    public async Task CapabilitiesWithoutAvailabilityRevisionAreNotMarkedAvailable()
    {
        // The operator deployment guard is preserved at the coordinator level: a capability
        // with no availability revision row (not yet deployed) is skipped, never flipped.
        var identity = new FakeIdentityStore();
        var availability = new FakeAvailabilityStore([new CloudCapabilityAvailabilityView("inference.chat", "not_configured", 1)], ["inference.chat"]);
        var provisioning = Create(identity, Catalog.Select(Capability).ToArray(), availability,
            new FakeEntitlementStore(), new FakeAuditStore(), enabled: true,
            deployments: new FakeDeploymentStore([("inference.chat", true)]));

        await provisioning.ReconcileAsync(CancellationToken.None);

        var put = Assert.Single(availability.Puts);
        Assert.Equal("inference.chat", put.CapabilityId);
        Assert.Equal("available", put.Availability);
        Assert.DoesNotContain(availability.Puts, p => p.CapabilityId != "inference.chat");
    }

    [Fact]
    public async Task SecondRunWithUnchangedStateIsANoOp()
    {
        var identity = new FakeIdentityStore { Result = new HostAccessIdentityProvisioningResult(false, []) };
        var entitlements = new FakeEntitlementStore();
        foreach (var id in Catalog)
            entitlements.Values[(HostAccessIdentities.PlatformTenantId, id)] = new CloudTenantEntitlement
            {
                TenantId = HostAccessIdentities.PlatformTenantId,
                CapabilityId = id,
                PlanGranted = true,
                ExpiresAt = null,
                Revision = 1,
            };
        var availability = new FakeAvailabilityStore(Catalog.Select(id => new CloudCapabilityAvailabilityView(id, "available", 2)).ToArray());
        var audit = new FakeAuditStore();
        var provisioning = Create(identity, Catalog.Select(Capability).ToArray(), availability, entitlements, audit, enabled: true);

        await provisioning.ReconcileAsync(CancellationToken.None);

        Assert.Empty(entitlements.Puts);
        Assert.Empty(availability.Puts);
        Assert.Empty(audit.Records);
    }

    [Fact]
    public async Task CapabilityWithoutEnabledDeploymentIsSkippedWithNoAvailabilityAudit()
    {
        // A disabled deployment does not satisfy the store's "enabled worker deployment"
        // precondition, so the coordinator must skip the capability without calling PutAsync
        // and without emitting a "catalog.availability.changed | deployment_required" audit row.
        var identity = new FakeIdentityStore { Result = new HostAccessIdentityProvisioningResult(false, []) };
        var availability = new FakeAvailabilityStore([new CloudCapabilityAvailabilityView("inference.chat", "not_configured", 1)]);
        var deployments = new FakeDeploymentStore([("inference.chat", false)]);
        var provisioning = Create(identity, Catalog.Select(Capability).ToArray(), availability,
            new FakeEntitlementStore(), new FakeAuditStore(), enabled: true, deployments: deployments);

        await provisioning.ReconcileAsync(CancellationToken.None);

        Assert.Empty(availability.Puts);
        Assert.Empty(availability.Audits);
    }

    [Fact]
    public async Task RepeatedReconcileDoesNotAccumulateAvailabilityAuditRows()
    {
        // A capability with no enabled deployment must be skipped on every reconcile, so a
        // second reconcile produces no additional availability writes or audit rows.
        var identity = new FakeIdentityStore { Result = new HostAccessIdentityProvisioningResult(false, []) };
        var availability = new FakeAvailabilityStore([new CloudCapabilityAvailabilityView("inference.chat", "not_configured", 1)]);
        var deployments = new FakeDeploymentStore([("inference.chat", false)]);
        var provisioning = Create(identity, Catalog.Select(Capability).ToArray(), availability,
            new FakeEntitlementStore(), new FakeAuditStore(), enabled: true, deployments: deployments);

        await provisioning.ReconcileAsync(CancellationToken.None);
        await provisioning.ReconcileAsync(CancellationToken.None);

        Assert.Empty(availability.Puts);
        Assert.Empty(availability.Audits);
    }

    private static CloudHostAccessProvisioning Create(
        IHostAccessIdentityStore identity,
        CloudCapabilityDefinition[] catalog,
        ICloudCapabilityAvailabilityStore availability,
        ICloudEntitlementAdministrationStore entitlements,
        ICloudBootstrapAuditStore audit,
        bool enabled,
        ICloudDeploymentStore? deployments = null) =>
        new(identity, new FakeReader(catalog), availability, deployments ?? new FakeDeploymentStore(), entitlements, audit,
            Config((CloudHostAccessProvisioning.EnabledKey, enabled)),
            NullLogger<CloudHostAccessProvisioning>.Instance);

    private static IConfiguration Config(params (string Key, bool Value)[] values)
    {
        var items = new Dictionary<string, string?>();
        foreach (var (key, value) in values)
            items[key] = value ? "true" : "false";
        return new ConfigurationBuilder().AddInMemoryCollection(items).Build();
    }

    private static CloudCapabilityDefinition Capability(string id) => new()
    {
        Id = id,
        Name = id,
        Description = "Test capability",
        ContractVersion = "v1",
        BillingUnit = "request",
        PlatformAvailability = "not_configured",
        Dependencies = "[]",
        Modalities = "[]",
        AllowedRegions = "[]",
    };

    private sealed class FakeIdentityStore : IHostAccessIdentityStore
    {
        public int Calls { get; private set; }
        public HostAccessIdentityProvisioningResult Result { get; set; } =
            new(true, ["host.tenant.provisioned", "host.application.provisioned", "host.membership.provisioned"]);

        public Task<HostAccessIdentityProvisioningResult> ReconcileAsync(CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(Result);
        }
    }

    private sealed class FakeReader(IReadOnlyList<CloudCapabilityDefinition> catalog) : ICloudCapabilityReader
    {
        public Task<IReadOnlyList<CloudCapabilityDefinition>> GetCatalogAsync(CancellationToken cancellationToken) =>
            Task.FromResult(catalog);

        public Task<CloudCapabilitySnapshot?> GetTenantAsync(CloudSubject subject, Guid tenantId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<CloudCapabilitySnapshot?> GetApplicationAsync(CloudSubject subject, Guid tenantId, Guid applicationId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class FakeAvailabilityStore : ICloudCapabilityAvailabilityStore
    {
        private readonly Dictionary<string, CloudCapabilityAvailabilityView> _values = new(StringComparer.Ordinal);
        private readonly HashSet<string> _enabledDeploymentCapabilities;

        public FakeAvailabilityStore()
        {
            _enabledDeploymentCapabilities = new HashSet<string>(StringComparer.Ordinal);
        }

        public FakeAvailabilityStore(IReadOnlyList<CloudCapabilityAvailabilityView>? initial, IEnumerable<string>? enabledDeploymentCapabilities = null)
        {
            if (initial is not null)
                foreach (var view in initial)
                    _values[view.CapabilityId] = view;
            _enabledDeploymentCapabilities = new HashSet<string>(enabledDeploymentCapabilities ?? [], StringComparer.Ordinal);
        }

        public List<(string CapabilityId, string Availability, long Revision)> Puts { get; } = [];

        public List<(string CapabilityId, string Outcome, bool Denied)> Audits { get; } = [];

        public Task<CloudCapabilityAvailabilityView?> GetAsync(string capabilityId, CancellationToken cancellationToken) =>
            Task.FromResult(_values.GetValueOrDefault(capabilityId));

        public Task<CloudCapabilityAvailabilityResult> PutAsync(CloudSubject actor, string traceId, string capabilityId,
            string availability, long revision, CancellationToken cancellationToken)
        {
            Puts.Add((capabilityId, availability, revision));
            if (!_values.TryGetValue(capabilityId, out var current) || current.Revision != revision)
                return Task.FromResult(new CloudCapabilityAvailabilityResult("conflict"));
            // Mirror the real store's deployment_required guard so the test can observe the
            // audit row that would otherwise be written when no enabled deployment exists.
            if (availability == "available" && !_enabledDeploymentCapabilities.Contains(capabilityId))
            {
                Audits.Add((capabilityId, "deployment_required", false));
                return Task.FromResult(new CloudCapabilityAvailabilityResult("deployment_required"));
            }
            var next = new CloudCapabilityAvailabilityView(capabilityId, availability, current.Revision + 1);
            _values[capabilityId] = next;
            return Task.FromResult(new CloudCapabilityAvailabilityResult("succeeded", next));
        }

        public Task RecordAsync(CloudSubject actor, string traceId, string capabilityId, string outcome, bool denied,
            CancellationToken cancellationToken)
        {
            Audits.Add((capabilityId, outcome, denied));
            return Task.CompletedTask;
        }
    }

    private sealed class FakeDeploymentStore : ICloudDeploymentStore
    {
        private readonly Dictionary<string, List<CloudWorkerDeployment>> _deployments = new(StringComparer.Ordinal);

        public FakeDeploymentStore()
        {
        }

        public FakeDeploymentStore(IEnumerable<(string CapabilityId, bool Enabled)> seed)
        {
            foreach (var (capabilityId, enabled) in seed)
            {
                if (!_deployments.TryGetValue(capabilityId, out var list))
                    _deployments[capabilityId] = list = [];
                list.Add(new CloudWorkerDeployment
                {
                    Id = Guid.NewGuid(),
                    CapabilityId = capabilityId,
                    EndpointReference = $"https://{capabilityId}.example/",
                    Transport = "https-mtls",
                    Region = "test",
                    ContractVersion = "v1",
                    ImageDigest = "sha256:" + new string('0', 64),
                    Enabled = enabled,
                });
            }
        }

        public Task<string> PutAsync(CloudSubject actor, string traceId, CloudWorkerDeployment deployment, long expectedRevision,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task RecordAsync(CloudSubject actor, string traceId, Guid deploymentId, string outcome,
            CancellationToken cancellationToken) => Task.CompletedTask;

        public Task RecordDeniedAsync(CloudSubject actor, string traceId, Guid deploymentId,
            CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlyList<CloudWorkerDeployment>> ListAsync(string capabilityId, int offset, int limit,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CloudWorkerDeployment>>(
                (_deployments.GetValueOrDefault(capabilityId) ?? []).Skip(offset).Take(limit).ToArray());
    }

    private sealed class FakeEntitlementStore : ICloudEntitlementAdministrationStore
    {
        public Dictionary<(Guid TenantId, string CapabilityId), CloudTenantEntitlement> Values { get; } = [];

        public List<(Guid TenantId, string CapabilityId, CloudEntitlementChange Change, int Revision)> Puts { get; } = [];

        public Task<CloudTenantEntitlement?> GetAsync(Guid tenantId, string capabilityId, CancellationToken cancellationToken) =>
            Task.FromResult(Values.GetValueOrDefault((tenantId, capabilityId)));

        public Task<CloudEntitlementResult> PutAsync(CloudSubject actor, string traceId, Guid tenantId, string capabilityId,
            CloudEntitlementChange change, int revision, CancellationToken cancellationToken)
        {
            Puts.Add((tenantId, capabilityId, change, revision));
            var key = (tenantId, capabilityId);
            if (!Values.TryGetValue(key, out var current))
            {
                if (revision != 0)
                    return Task.FromResult(new CloudEntitlementResult("conflict"));
                var created = new CloudTenantEntitlement
                {
                    TenantId = tenantId,
                    CapabilityId = capabilityId,
                    PlanGranted = change.PlanGranted,
                    ExpiresAt = change.ExpiresAt,
                    Revision = 1,
                };
                Values[key] = created;
                return Task.FromResult(new CloudEntitlementResult("succeeded", created));
            }
            if (current.Revision != revision)
                return Task.FromResult(new CloudEntitlementResult("conflict"));
            var updated = new CloudTenantEntitlement
            {
                TenantId = tenantId,
                CapabilityId = capabilityId,
                PlanGranted = change.PlanGranted,
                ExpiresAt = change.ExpiresAt,
                Revision = current.Revision + 1,
            };
            Values[key] = updated;
            return Task.FromResult(new CloudEntitlementResult("succeeded", updated));
        }

        public Task RecordAsync(CloudSubject actor, string traceId, Guid tenantId, string capabilityId, string outcome, bool denied,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FakeAuditStore : ICloudBootstrapAuditStore
    {
        public List<(Guid TenantId, string CapabilityId, string Outcome)> Records { get; } = [];

        public Task RecordAsync(CloudSubject actor, string traceId, Guid tenantId, string capabilityId, string outcome,
            CancellationToken cancellationToken)
        {
            Records.Add((tenantId, capabilityId, outcome));
            return Task.CompletedTask;
        }
    }
}
