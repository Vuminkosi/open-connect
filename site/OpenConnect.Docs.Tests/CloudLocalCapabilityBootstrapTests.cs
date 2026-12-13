using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenConnect.Docs.Cloud;
using Xunit;

namespace OpenConnect.Docs.Tests;

public sealed class CloudLocalCapabilityBootstrapTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly string[] Catalog = ["inference.chat", "voice.synthesize", "translation.translate"];

    [Fact]
    public async Task FlagTrueMarksEveryCapabilityAvailableAndEntitlesAndAuditsOnce()
    {
        var reader = new FakeReader(Catalog.Select(Capability).ToArray());
        var availability = new FakeAvailabilityStore(
            Catalog.Select(id => new CloudCapabilityAvailabilityView(id, "not_configured", 1)).ToArray(), Catalog);
        var entitlements = new FakeEntitlementStore();
        var audit = new FakeAuditStore();
        var seed = Create(reader, availability, entitlements, audit, entitleAll: true,
            deployments: new FakeDeploymentStore(Catalog.Select(id => (id, true))));

        var outcome = await seed.ReconcileAsync(Tenant, CancellationToken.None);

        Assert.True(outcome.Applied);
        Assert.Equal(Catalog.Length, outcome.AvailabilityChanges);
        Assert.Equal(Catalog.Length, outcome.EntitlementChanges);
        Assert.All(Catalog, id => Assert.Equal("available", availability.Values[id]!.Availability));
        Assert.All(Catalog, id =>
        {
            var entitlement = entitlements.Values[(Tenant, id)];
            Assert.True(entitlement.PlanGranted);
            Assert.Null(entitlement.ExpiresAt);
            Assert.Equal(1, entitlement.Revision);
        });
        Assert.Equal(Catalog.Length, audit.Records.Count);
        Assert.All(audit.Records, record => Assert.Equal("capability.entitlement.seeded", record.Action));
    }

    [Fact]
    public async Task SecondRunWithUnchangedStateIsANoOp()
    {
        var reader = new FakeReader(Catalog.Select(Capability).ToArray());
        var availability = new FakeAvailabilityStore(Catalog.Select(id => new CloudCapabilityAvailabilityView(id, "available", 2)).ToArray());
        var entitlements = new FakeEntitlementStore();
        foreach (var id in Catalog)
            entitlements.Values[(Tenant, id)] = new CloudTenantEntitlement { TenantId = Tenant, CapabilityId = id, PlanGranted = true, ExpiresAt = null, Revision = 1 };
        var audit = new FakeAuditStore();
        var seed = Create(reader, availability, entitlements, audit, entitleAll: true);

        var outcome = await seed.ReconcileAsync(Tenant, CancellationToken.None);

        Assert.False(outcome.Applied);
        Assert.Equal(0, outcome.AvailabilityChanges);
        Assert.Equal(0, outcome.EntitlementChanges);
        Assert.Empty(availability.Puts);
        Assert.Empty(entitlements.Puts);
        Assert.Empty(audit.Records);
    }

    [Fact]
    public async Task FlagFalseWritesNothing()
    {
        var reader = new FakeReader(Catalog.Select(Capability).ToArray());
        var availability = new FakeAvailabilityStore(Catalog.Select(id => new CloudCapabilityAvailabilityView(id, "not_configured", 1)).ToArray());
        var entitlements = new FakeEntitlementStore();
        var audit = new FakeAuditStore();
        var seed = Create(reader, availability, entitlements, audit, entitleAll: false);

        var outcome = await seed.ReconcileAsync(Tenant, CancellationToken.None);

        Assert.False(outcome.Applied);
        Assert.Equal(0, outcome.AvailabilityChanges);
        Assert.Equal(0, outcome.EntitlementChanges);
        Assert.Empty(availability.Puts);
        Assert.Empty(entitlements.Puts);
        Assert.Empty(audit.Records);
    }

    [Fact]
    public async Task ExistingHigherEntitlementRevisionIsNotLowered()
    {
        var reader = new FakeReader([Capability("inference.chat")]);
        var availability = new FakeAvailabilityStore([new CloudCapabilityAvailabilityView("inference.chat", "available", 3)]);
        var entitlements = new FakeEntitlementStore();
        entitlements.Values[(Tenant, "inference.chat")] = new CloudTenantEntitlement
        {
            TenantId = Tenant,
            CapabilityId = "inference.chat",
            PlanGranted = false,
            ExpiresAt = null,
            Revision = 7,
        };
        var audit = new FakeAuditStore();
        var seed = Create(reader, availability, entitlements, audit, entitleAll: true);

        var outcome = await seed.ReconcileAsync(Tenant, CancellationToken.None);

        Assert.Equal(1, outcome.EntitlementChanges);
        var put = Assert.Single(entitlements.Puts);
        Assert.Equal(7, put.Revision);
        Assert.Equal(8, entitlements.Values[(Tenant, "inference.chat")].Revision);
        Assert.True(entitlements.Values[(Tenant, "inference.chat")].PlanGranted);
    }

    [Fact]
    public async Task CapabilityWithoutEnabledDeploymentIsSkippedWithNoAvailabilityAudit()
    {
        // A disabled deployment does not satisfy the store's "enabled worker deployment"
        // precondition, so the bootstrap must skip the capability without calling PutAsync and
        // without emitting a "catalog.availability.changed | deployment_required" audit row.
        var reader = new FakeReader([Capability("inference.chat")]);
        var availability = new FakeAvailabilityStore([new CloudCapabilityAvailabilityView("inference.chat", "not_configured", 1)]);
        var deployments = new FakeDeploymentStore([("inference.chat", false)]);
        var seed = Create(reader, availability, new FakeEntitlementStore(), new FakeAuditStore(), entitleAll: true,
            deployments: deployments);

        var outcome = await seed.ReconcileAsync(Tenant, CancellationToken.None);

        Assert.Equal(0, outcome.AvailabilityChanges);
        Assert.Empty(availability.Puts);
        Assert.Empty(availability.Audits);
    }

    [Fact]
    public async Task RepeatedReconcileDoesNotAccumulateAvailabilityAuditRows()
    {
        // A capability with no enabled deployment must be skipped on every reconcile, so a second
        // reconcile produces no additional availability writes or audit rows.
        var reader = new FakeReader([Capability("inference.chat")]);
        var availability = new FakeAvailabilityStore([new CloudCapabilityAvailabilityView("inference.chat", "not_configured", 1)]);
        var deployments = new FakeDeploymentStore([("inference.chat", false)]);
        var seed = Create(reader, availability, new FakeEntitlementStore(), new FakeAuditStore(), entitleAll: true,
            deployments: deployments);

        await seed.ReconcileAsync(Tenant, CancellationToken.None);
        await seed.ReconcileAsync(Tenant, CancellationToken.None);

        Assert.Empty(availability.Puts);
        Assert.Empty(availability.Audits);
    }

    private static CloudLocalCapabilityBootstrap Create(
        ICloudCapabilityReader reader,
        ICloudCapabilityAvailabilityStore availability,
        ICloudEntitlementAdministrationStore entitlements,
        ICloudBootstrapAuditStore audit,
        bool entitleAll,
        ICloudDeploymentStore? deployments = null) =>
        new(reader, availability, deployments ?? new FakeDeploymentStore(), entitlements, audit,
            Config(entitleAll), NullLogger<CloudLocalCapabilityBootstrap>.Instance);

    private static IConfiguration Config(bool entitleAll) => new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?> { [CloudLocalCapabilityBootstrap.EntitleAllKey] = entitleAll ? "true" : "false" }).Build();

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
        private readonly HashSet<string> _enabledDeploymentCapabilities;

        public FakeAvailabilityStore(IReadOnlyList<CloudCapabilityAvailabilityView>? initial, IEnumerable<string>? enabledDeploymentCapabilities = null)
        {
            if (initial is not null)
                foreach (var view in initial)
                    Values[view.CapabilityId] = view;
            _enabledDeploymentCapabilities = new HashSet<string>(enabledDeploymentCapabilities ?? [], StringComparer.Ordinal);
        }

        public Dictionary<string, CloudCapabilityAvailabilityView> Values { get; } = new(StringComparer.Ordinal);

        public List<(string CapabilityId, string Availability, long Revision)> Puts { get; } = [];

        public List<(string CapabilityId, string Outcome, bool Denied)> Audits { get; } = [];

        public Task<CloudCapabilityAvailabilityView?> GetAsync(string capabilityId, CancellationToken cancellationToken) =>
            Task.FromResult(Values.GetValueOrDefault(capabilityId));

        public Task<CloudCapabilityAvailabilityResult> PutAsync(CloudSubject actor, string traceId, string capabilityId,
            string availability, long revision, CancellationToken cancellationToken)
        {
            Puts.Add((capabilityId, availability, revision));
            if (!Values.TryGetValue(capabilityId, out var current) || current.Revision != revision)
                return Task.FromResult(new CloudCapabilityAvailabilityResult("conflict"));
            // Mirror the real store's deployment_required guard so the test can observe the
            // audit row that would otherwise be written when no enabled deployment exists.
            if (availability == "available" && !_enabledDeploymentCapabilities.Contains(capabilityId))
            {
                Audits.Add((capabilityId, "deployment_required", false));
                return Task.FromResult(new CloudCapabilityAvailabilityResult("deployment_required"));
            }
            var next = new CloudCapabilityAvailabilityView(capabilityId, availability, current.Revision + 1);
            Values[capabilityId] = next;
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
        public List<(Guid TenantId, string CapabilityId, string Outcome, string Action)> Records { get; } = [];

        public Task RecordAsync(CloudSubject actor, string traceId, Guid tenantId, string capabilityId, string outcome,
            CancellationToken cancellationToken)
        {
            Records.Add((tenantId, capabilityId, outcome, "capability.entitlement.seeded"));
            return Task.CompletedTask;
        }
    }
}
