using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using OpenConnect.Abstractions;
using OpenConnect.Docs.Cloud;
using Xunit;

namespace OpenConnect.Docs.Tests;

public sealed class CloudSecurityEvidencePersistenceAndStatsTests
{
    private sealed class TestSecurityEvidenceDbContext(DbContextOptions<TestSecurityEvidenceDbContext> options) : DbContext(options)
    {
        public DbSet<CloudSecurityEvidenceEntity> SecurityEvidence => Set<CloudSecurityEvidenceEntity>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureCloudSecurityEvidence();
        }
    }

    private sealed class SimpleDbContextFactory(DbContextOptions<TestSecurityEvidenceDbContext> options)
        : IDbContextFactory<TestSecurityEvidenceDbContext>
    {
        public TestSecurityEvidenceDbContext CreateDbContext() => new(options);
    }

    [Fact]
    public async Task EfCloudSecurityEvidenceStore_paginates_beyond_10000_events_detects_conflict_and_computes_stats_and_traces()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TestSecurityEvidenceDbContext>()
            .UseSqlite(connection)
            .Options;

        await using (var setup = new TestSecurityEvidenceDbContext(options))
        {
            await setup.Database.EnsureCreatedAsync();
        }

        var factory = new SimpleDbContextFactory(options);
        var store = new EfCloudSecurityEvidenceStore<TestSecurityEvidenceDbContext>(factory);

        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var appId = Guid.NewGuid().ToString("D");
        var baseTime = new DateTimeOffset(2026, 11, 28, 10, 0, 0, TimeSpan.Zero);

        // Seed 10,050 events directly into DB for tenantA (verifying unbounded history beyond 500 and 10,000)
        // plus 2 events for tenantB (cross-tenant isolation).
        var oldestEventId = Guid.NewGuid();
        var sharedTraceId = "trace-firewall-chain-001";
        await using (var bulk = new TestSecurityEvidenceDbContext(options))
        {
            for (var i = 0; i < 10_050; i++)
            {
                var evId = i == 0 ? oldestEventId : Guid.NewGuid();
                var isBlocked = i % 10 == 0;
                var isUncorrelatable = i == 1; // 1 event missing traceId -> coverageStatus must be unknown_coverage
                var trace = i is 2 or 3 ? sharedTraceId : (isUncorrelatable ? null : $"trace-{i}");
                var ev = SecurityEvidenceEvent.Create(
                    eventId: evId,
                    requestId: Guid.NewGuid().ToString("D"),
                    tenantId: tenantA.ToString("D"),
                    applicationId: appId,
                    occurredAt: baseTime.AddSeconds(i),
                    capability: isBlocked ? "waf" : "pii",
                    boundary: isBlocked ? "gateway-ingress" : "text-egress",
                    detectorId: isBlocked ? "owasp-crs" : "rules",
                    detectorVersion: "1.0.0",
                    policyRevision: "v1",
                    inspectionStatus: SecurityInspectionStatus.Completed,
                    decision: isBlocked ? SecurityEvidenceDecision.Block : SecurityEvidenceDecision.Allow,
                    enforcementOutcome: isBlocked ? SecurityEnforcementOutcome.Prevented : SecurityEnforcementOutcome.Executed,
                    reasonCode: isBlocked ? "waf_crs_blocked" : "sanitized",
                    categoryCounts: null,
                    durationMs: isBlocked ? 25 : 4,
                    traceId: trace);
                bulk.SecurityEvidence.Add(new CloudSecurityEvidenceEntity
                {
                    TenantId = ev.TenantId,
                    ApplicationId = ev.ApplicationId,
                    EventId = ev.EventId,
                    RequestId = ev.RequestId,
                    TraceId = ev.TraceId,
                    OccurredAtUtc = ev.OccurredAt.UtcDateTime,
                    Capability = ev.Capability,
                    Boundary = ev.Boundary,
                    DetectorId = ev.DetectorId,
                    DetectorVersion = ev.DetectorVersion,
                    PolicyRevision = ev.PolicyRevision,
                    InspectionStatus = (int)ev.InspectionStatus,
                    Decision = (int)ev.Decision,
                    EnforcementOutcome = (int)ev.EnforcementOutcome,
                    ReasonCode = ev.ReasonCode,
                    CategoryCountsJson = "{}",
                    DurationMs = ev.DurationMs,
                    IntegrityDigest = ev.IntegrityDigest,
                });
            }

            // Tenant B event
            var bEv = SecurityEvidenceEvent.Create(
                eventId: Guid.NewGuid(),
                requestId: Guid.NewGuid().ToString("D"),
                tenantId: tenantB.ToString("D"),
                applicationId: appId,
                occurredAt: baseTime.AddHours(5),
                capability: "malware",
                boundary: "upload-release",
                detectorId: "clamav",
                detectorVersion: "1.4",
                policyRevision: "v1",
                inspectionStatus: SecurityInspectionStatus.Completed,
                decision: SecurityEvidenceDecision.Block,
                enforcementOutcome: SecurityEnforcementOutcome.Prevented,
                reasonCode: "malware_detected",
                categoryCounts: null,
                durationMs: 120,
                traceId: sharedTraceId);
            bulk.SecurityEvidence.Add(new CloudSecurityEvidenceEntity
            {
                TenantId = bEv.TenantId,
                ApplicationId = bEv.ApplicationId,
                EventId = bEv.EventId,
                RequestId = bEv.RequestId,
                TraceId = bEv.TraceId,
                OccurredAtUtc = bEv.OccurredAt.UtcDateTime,
                Capability = bEv.Capability,
                Boundary = bEv.Boundary,
                DetectorId = bEv.DetectorId,
                DetectorVersion = bEv.DetectorVersion,
                PolicyRevision = bEv.PolicyRevision,
                InspectionStatus = (int)bEv.InspectionStatus,
                Decision = (int)bEv.Decision,
                EnforcementOutcome = (int)bEv.EnforcementOutcome,
                ReasonCode = bEv.ReasonCode,
                CategoryCountsJson = "{}",
                DurationMs = bEv.DurationMs,
                IntegrityDigest = bEv.IntegrityDigest,
            });
            await bulk.SaveChangesAsync();
        }

        // 1. Direct ID lookup finds the very oldest event (beyond 500 and beyond 10,000!)
        var oldest = store.GetById(tenantA, oldestEventId);
        Assert.NotNull(oldest);
        Assert.Equal(oldestEventId, oldest.EventId);
        // Cross-tenant GetById returns null
        Assert.Null(store.GetById(tenantB, oldestEventId));

        // 2. Keyset pagination works cleanly and reports exact total > 10,000
        var page1 = store.Query(tenantA, new CloudSecurityEvidenceFilter(Take: 50));
        Assert.Equal(10_050, page1.TotalMatching);
        Assert.Equal(50, page1.Events.Count);
        Assert.True(page1.HasMore);
        Assert.NotNull(page1.NextCursorOccurredAtUtc);
        Assert.NotNull(page1.NextCursorEventId);

        var page2 = store.Query(tenantA, new CloudSecurityEvidenceFilter(
            Take: 50,
            CursorOccurredAtUtc: page1.NextCursorOccurredAtUtc,
            CursorEventId: page1.NextCursorEventId));
        Assert.Equal(50, page2.Events.Count);
        Assert.DoesNotContain(page2.Events[0].EventId, page1.Events.Select(e => e.EventId));

        // 3. Deduplication vs IntegrityDigest Conflict
        var dupEv = SecurityEvidenceEvent.Create(
            eventId: Guid.NewGuid(),
            requestId: Guid.NewGuid().ToString("D"),
            tenantId: tenantA.ToString("D"),
            applicationId: appId,
            occurredAt: baseTime.AddHours(6),
            capability: "database-fencing",
            boundary: "database-command",
            detectorId: "host-database-fencing",
            detectorVersion: "1.0.0",
            policyRevision: "v1",
            inspectionStatus: SecurityInspectionStatus.Completed,
            decision: SecurityEvidenceDecision.Block,
            enforcementOutcome: SecurityEnforcementOutcome.Prevented,
            reasonCode: "write_not_allowed",
            categoryCounts: null,
            durationMs: 3,
            traceId: "trace-db-1");
        var firstRec = await store.RecordAsync(dupEv);
        Assert.True(firstRec.Recorded && !firstRec.Deduplicated);

        var replaySame = await store.RecordAsync(dupEv);
        Assert.True(replaySame.Recorded && replaySame.Deduplicated);

        var conflicting = SecurityEvidenceEvent.Create(
            eventId: dupEv.EventId,
            requestId: dupEv.RequestId,
            tenantId: dupEv.TenantId,
            applicationId: dupEv.ApplicationId,
            occurredAt: dupEv.OccurredAt,
            capability: dupEv.Capability,
            boundary: dupEv.Boundary,
            detectorId: dupEv.DetectorId,
            detectorVersion: dupEv.DetectorVersion,
            policyRevision: dupEv.PolicyRevision,
            inspectionStatus: SecurityInspectionStatus.Completed,
            decision: SecurityEvidenceDecision.Allow, // tampered!
            enforcementOutcome: SecurityEnforcementOutcome.Executed,
            reasonCode: "allowed",
            categoryCounts: null,
            durationMs: 3,
            traceId: "trace-db-1");
        var conflictRec = await store.RecordAsync(conflicting);
        Assert.False(conflictRec.Recorded);
        Assert.Equal("digest_conflict", conflictRec.ReasonCode);

        // 4. Persisted Firewall Traffic Stats reflect all 10,051 events for tenantA, isolate tenantB, and flag missing trace as unknown_coverage
        var stats = store.GetTrafficStats(tenantA);
        Assert.Equal(10_051, stats.TotalInspected);
        Assert.Equal(1_006, stats.Blocked); // 1005 waf + 1 db-fencing
        Assert.Equal(1_006, stats.Prevented);
        Assert.Equal(9_045, stats.Allowed);
        Assert.Equal(1, stats.Uncorrelatable);
        Assert.Equal(CloudSecurityCoverageClassifier.UnknownCoverage, stats.CoverageStatus);
        Assert.Contains(stats.ByBoundary, b => b.Boundary == "gateway-ingress" && b.Blocked == 1_005);
        Assert.Contains(stats.ByBoundary, b => b.Boundary == "database-command" && b.Blocked == 1);
        Assert.Equal(9_046, stats.LatencyBuckets.Under10Ms);
        Assert.Equal(1_005, stats.LatencyBuckets.From10To50Ms);

        // 5. Trace drill-down returns only tenantA's ordered events for sharedTraceId (never tenantB's)
        var chain = store.GetTraceChain(tenantA, sharedTraceId);
        Assert.NotNull(chain);
        Assert.Equal(2, chain.EventCount);
        Assert.All(chain.Events, e => Assert.Equal(tenantA.ToString("D"), e.TenantId));
    }

    [Fact]
    public void CloudSecurityCoverageClassifier_marks_missing_trace_ids_as_unknown_coverage_never_full()
    {
        var result = CloudSecurityCoverageClassifier.FromTraces(
            cloudEvidenceCount: 5,
            hostEvidenceCount: 5,
            cloudTraceIds: [null, "", "   "],
            hostTraceIds: ["trace-1"]);
        Assert.Equal(CloudSecurityCoverageClassifier.UnknownCoverage, result.CoverageStatus);

        var partialNull = CloudSecurityCoverageClassifier.FromTraces(
            cloudEvidenceCount: 2,
            hostEvidenceCount: 2,
            cloudTraceIds: ["trace-1", null],
            hostTraceIds: ["trace-1"]);
        Assert.Equal(CloudSecurityCoverageClassifier.UnknownCoverage, partialNull.CoverageStatus);
    }

    [Fact]
    public void CloudSecurityEvidenceParser_accepts_real_producer_capabilities_and_boundaries()
    {
        var identity = new CloudCredentialIdentity(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Production", new HashSet<string>(["all"]));
        var dbPayload = JsonDocument.Parse($$"""
        {
          "schemaVersion": "openconnect.security-evidence.v1",
          "eventId": "{{Guid.NewGuid():D}}",
          "requestId": "{{Guid.NewGuid():D}}",
          "traceId": "trace-real-producer-1",
          "occurredAt": "2026-11-28T12:00:00Z",
          "capability": "database-fencing",
          "boundary": "database-command",
          "detectorId": "host-database-fencing",
          "detectorVersion": "1.0.0",
          "policyRevision": "1",
          "inspectionStatus": "completed",
          "decision": "block",
          "enforcementOutcome": "prevented",
          "reasonCode": "write_not_allowed",
          "categoryCounts": {},
          "durationMs": 2
        }
        """).RootElement;

        var parsedDb = CloudSecurityEvidenceParser.Parse(dbPayload, identity);
        Assert.Equal("database-fencing", parsedDb.Capability);
        Assert.Equal("database-command", parsedDb.Boundary);

        var promptPayload = JsonDocument.Parse($$"""
        {
          "schemaVersion": "openconnect.security-evidence.v1",
          "eventId": "{{Guid.NewGuid():D}}",
          "requestId": "{{Guid.NewGuid():D}}",
          "traceId": "trace-real-producer-2",
          "occurredAt": "2026-11-28T12:00:00Z",
          "capability": "prompt_injection",
          "boundary": "agent-chat-client",
          "detectorId": "deberta-injection",
          "detectorVersion": "1.0.0",
          "policyRevision": "1",
          "inspectionStatus": "completed",
          "decision": "block",
          "enforcementOutcome": "prevented",
          "reasonCode": "prompt_injection_blocked",
          "categoryCounts": {"PROMPT_INJECTION": 1},
          "durationMs": 14
        }
        """).RootElement;

        var parsedPrompt = CloudSecurityEvidenceParser.Parse(promptPayload, identity);
        Assert.Equal("prompt_injection", parsedPrompt.Capability);
        Assert.Equal("agent-chat-client", parsedPrompt.Boundary);
    }

    [Fact]
    public async Task SecurityPlaygroundRuntimeService_denies_metadata_before_socket_and_marks_404_500_redirect_failed_not_executed()
    {
        var store = new CloudSecurityEvidenceStore();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenConnect:SecurityPlayground:ApprovedServiceBaseUrl"] = "https://approved.internal",
                ["OpenConnect:SecurityPlayground:WafDemoBaseUrl"] = "https://waf.internal"
            })
            .Build();

        var downstreamHits = 0;
        var nextStatus = HttpStatusCode.InternalServerError;
        using var spyHandler = new DelegateHandler(_ =>
        {
            downstreamHits++;
            return new HttpResponseMessage(nextStatus)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
        });

        var service = new SecurityPlaygroundRuntimeService(store, config, TimeProvider.System, workerClient: null, probeHandler: spyHandler);
        var tenantId = Guid.NewGuid();

        // 1. Denied metadata target must produce ZERO downstream hits
        var denied = await service.RunServiceFencingCheckAsync(tenantId, useDeniedTarget: true, CancellationToken.None);
        Assert.False(denied.Allowed);
        Assert.Equal("prevented", denied.EnforcementOutcome);
        Assert.Equal(0, downstreamHits);

        // 2. Approved service returning 500 must NOT be marked Allowed/Executed
        nextStatus = HttpStatusCode.InternalServerError;
        var err500 = await service.RunServiceFencingCheckAsync(tenantId, useDeniedTarget: false, CancellationToken.None);
        Assert.False(err500.Allowed);
        Assert.Equal("failed", err500.EnforcementOutcome);
        Assert.Equal("approved_service_http_error", err500.ReasonCode);

        // 3. Approved service returning 302 redirect must be blocked (prevented)
        nextStatus = HttpStatusCode.Found;
        var redir = await service.RunServiceFencingCheckAsync(tenantId, useDeniedTarget: false, CancellationToken.None);
        Assert.False(redir.Allowed);
        Assert.Equal("prevented", redir.EnforcementOutcome);
        Assert.Equal("redirect_blocked", redir.ReasonCode);

        // 4. WAF probe returning 404 must be marked failed (never allowed/executed)
        nextStatus = HttpStatusCode.NotFound;
        var waf404 = await service.RunWafCheckAsync(tenantId, sendAttackFixture: false, CancellationToken.None);
        Assert.False(waf404.BlockedByWaf);
        Assert.Equal("failed", waf404.EnforcementOutcome);
        Assert.Equal("waf_probe_http_error", waf404.ReasonCode);
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
