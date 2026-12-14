using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenConnect.Abstractions;

namespace OpenConnect.Docs.Cloud;

/// <summary>Persistent EF Core entity for content-free <c>openconnect.security-evidence.v1</c> records.</summary>
public sealed class CloudSecurityEvidenceEntity
{
    public string TenantId { get; set; } = string.Empty;
    public string ApplicationId { get; set; } = string.Empty;
    public Guid EventId { get; set; }
    public string RequestId { get; set; } = string.Empty;
    public string? TraceId { get; set; }
    public DateTime OccurredAtUtc { get; set; }
    public string Capability { get; set; } = string.Empty;
    public string Boundary { get; set; } = string.Empty;
    public string DetectorId { get; set; } = string.Empty;
    public string DetectorVersion { get; set; } = string.Empty;
    public string PolicyRevision { get; set; } = string.Empty;
    public int InspectionStatus { get; set; }
    public int Decision { get; set; }
    public int EnforcementOutcome { get; set; }
    public string ReasonCode { get; set; } = string.Empty;
    public string CategoryCountsJson { get; set; } = "{}";
    public long DurationMs { get; set; }
    public string IntegrityDigest { get; set; } = string.Empty;
}

/// <summary>Model-builder extension so <c>CloudControlPlaneDbContext</c> wires persistent security evidence in one call.</summary>
public static class CloudSecurityEvidenceModelBuilderExtensions
{
    public static ModelBuilder ConfigureCloudSecurityEvidence(this ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.Entity<CloudSecurityEvidenceEntity>(entity =>
        {
            entity.ToTable("security_evidence_v1");
            entity.HasKey(x => new { x.TenantId, x.ApplicationId, x.EventId });
            entity.Property(x => x.TenantId).HasMaxLength(64).IsRequired();
            entity.Property(x => x.ApplicationId).HasMaxLength(128).IsRequired();
            entity.Property(x => x.RequestId).HasMaxLength(128).IsRequired();
            entity.Property(x => x.TraceId).HasMaxLength(128);
            entity.Property(x => x.OccurredAtUtc).IsRequired();
            entity.Property(x => x.Capability).HasMaxLength(64).IsRequired();
            entity.Property(x => x.Boundary).HasMaxLength(64).IsRequired();
            entity.Property(x => x.DetectorId).HasMaxLength(128).IsRequired();
            entity.Property(x => x.DetectorVersion).HasMaxLength(128).IsRequired();
            entity.Property(x => x.PolicyRevision).HasMaxLength(128).IsRequired();
            entity.Property(x => x.ReasonCode).HasMaxLength(64).IsRequired();
            entity.Property(x => x.CategoryCountsJson).HasMaxLength(4096).IsRequired();
            entity.Property(x => x.IntegrityDigest).HasMaxLength(128).IsRequired();

            entity.HasIndex(x => new { x.TenantId, x.OccurredAtUtc, x.EventId });
            entity.HasIndex(x => new { x.TenantId, x.TraceId, x.OccurredAtUtc });
            entity.HasIndex(x => new { x.TenantId, x.Capability, x.OccurredAtUtc });
            entity.HasIndex(x => new { x.TenantId, x.EventId });
        });
        return modelBuilder;
    }
}

/// <summary>DI helper to register the persistent EF Core <see cref="ICloudSecurityEvidenceStore"/>.</summary>
public static class CloudSecurityEvidenceServiceCollectionExtensions
{
    public static IServiceCollection AddPersistentCloudSecurityEvidence<TContext>(this IServiceCollection services)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        services.Replace(ServiceDescriptor.Singleton<ICloudSecurityEvidenceStore, EfCloudSecurityEvidenceStore<TContext>>());
        return services;
    }
}

/// <summary>
/// Persistent EF Core implementation of <see cref="ICloudSecurityEvidenceStore"/> (S3 / SEC-07).
/// Enforces unique <c>(TenantId, ApplicationId, EventId)</c> with integrity-digest conflict detection,
/// indexed keyset/offset pagination across unbounded history (&gt;10,000 events), direct ID lookup,
/// real traffic-stats aggregation, and trace drill-down.
/// </summary>
public sealed class EfCloudSecurityEvidenceStore<TContext>(IDbContextFactory<TContext> dbFactory)
    : ICloudSecurityEvidenceStore
    where TContext : DbContext
{
    public async ValueTask<SecurityEvidenceRecordResult> RecordAsync(
        SecurityEvidenceEvent evidence,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var set = db.Set<CloudSecurityEvidenceEntity>();

        var existing = await set.AsNoTracking()
            .FirstOrDefaultAsync(
                x => x.TenantId == evidence.TenantId &&
                     x.ApplicationId == evidence.ApplicationId &&
                     x.EventId == evidence.EventId,
                cancellationToken)
            .ConfigureAwait(false);

        if (existing is not null)
        {
            if (!string.Equals(existing.IntegrityDigest, evidence.IntegrityDigest, StringComparison.OrdinalIgnoreCase))
                return new SecurityEvidenceRecordResult(Recorded: false, Deduplicated: false, ReasonCode: "digest_conflict");
            return new SecurityEvidenceRecordResult(Recorded: true, Deduplicated: true, ReasonCode: "duplicate_event");
        }

        var entity = ToEntity(evidence);
        set.Add(entity);
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new SecurityEvidenceRecordResult(Recorded: true, Deduplicated: false, ReasonCode: "recorded");
        }
        catch (DbUpdateException)
        {
            var raced = await set.AsNoTracking()
                .FirstOrDefaultAsync(
                    x => x.TenantId == evidence.TenantId &&
                         x.ApplicationId == evidence.ApplicationId &&
                         x.EventId == evidence.EventId,
                    cancellationToken)
                .ConfigureAwait(false);
            if (raced is null)
                throw;
            if (!string.Equals(raced.IntegrityDigest, evidence.IntegrityDigest, StringComparison.OrdinalIgnoreCase))
                return new SecurityEvidenceRecordResult(Recorded: false, Deduplicated: false, ReasonCode: "digest_conflict");
            return new SecurityEvidenceRecordResult(Recorded: true, Deduplicated: true, ReasonCode: "duplicate_event");
        }
    }

    public CloudSecurityEvidencePage Query(Guid tenantId, CloudSecurityEvidenceFilter filter)
    {
        if (tenantId == Guid.Empty)
            throw new ArgumentException("TenantId is required.", nameof(tenantId));
        ArgumentNullException.ThrowIfNull(filter);

        var skip = Math.Max(0, filter.Skip);
        var take = Math.Clamp(filter.Take, 1, 100);
        var tenantKey = tenantId.ToString("D");

        using var db = dbFactory.CreateDbContext();
        var query = ApplyFilters(db.Set<CloudSecurityEvidenceEntity>().AsNoTracking(), tenantKey, filter);
        var totalMatching = query.Count();

        IQueryable<CloudSecurityEvidenceEntity> ordered = query
            .OrderByDescending(x => x.OccurredAtUtc)
            .ThenByDescending(x => x.EventId);

        if (filter.CursorOccurredAtUtc is { } cursorAt)
        {
            var cursorUtc = cursorAt.UtcDateTime;
            var cursorId = filter.CursorEventId ?? Guid.Empty;
            ordered = ordered.Where(x =>
                x.OccurredAtUtc < cursorUtc ||
                (x.OccurredAtUtc == cursorUtc && x.EventId.CompareTo(cursorId) < 0));
            skip = 0;
        }

        var pageRows = ordered.Skip(skip).Take(take + 1).ToList();
        var hasMore = pageRows.Count > take;
        if (hasMore)
            pageRows.RemoveAt(pageRows.Count - 1);

        var events = pageRows.Select(FromEntity).ToArray();
        var last = events.Length > 0 ? events[^1] : null;
        return new CloudSecurityEvidencePage(
            events,
            totalMatching,
            hasMore,
            hasMore && last is not null ? last.OccurredAt : null,
            hasMore && last is not null ? last.EventId : null);
    }

    public SecurityEvidenceEvent? GetById(Guid tenantId, Guid eventId)
    {
        if (tenantId == Guid.Empty || eventId == Guid.Empty)
            return null;
        var tenantKey = tenantId.ToString("D");
        using var db = dbFactory.CreateDbContext();
        var row = db.Set<CloudSecurityEvidenceEntity>().AsNoTracking()
            .FirstOrDefault(x => x.TenantId == tenantKey && x.EventId == eventId);
        return row is null ? null : FromEntity(row);
    }

    public CloudFirewallTrafficStats GetTrafficStats(Guid tenantId, CloudFirewallTrafficStatsFilter? filter = null)
    {
        if (tenantId == Guid.Empty)
            throw new ArgumentException("TenantId is required.", nameof(tenantId));
        var tenantKey = tenantId.ToString("D");
        using var db = dbFactory.CreateDbContext();
        IQueryable<CloudSecurityEvidenceEntity> query = db.Set<CloudSecurityEvidenceEntity>()
            .AsNoTracking()
            .Where(x => x.TenantId == tenantKey);

        if (filter is not null)
        {
            if (!string.IsNullOrWhiteSpace(filter.Capability))
            {
                var cap = filter.Capability.Trim();
                query = query.Where(x => x.Capability == cap);
            }
            if (!string.IsNullOrWhiteSpace(filter.Boundary))
            {
                var bnd = filter.Boundary.Trim();
                query = query.Where(x => x.Boundary == bnd);
            }
            if (filter.FromUtc is { } fromUtc)
            {
                var from = fromUtc.UtcDateTime;
                query = query.Where(x => x.OccurredAtUtc >= from);
            }
            if (filter.ToUtc is { } toUtc)
            {
                var to = toUtc.UtcDateTime;
                query = query.Where(x => x.OccurredAtUtc < to);
            }
        }

        var events = query.AsEnumerable().Select(FromEntity).ToArray();
        return CloudFirewallTrafficStatsAggregator.Aggregate(events);
    }

    public CloudFirewallTraceChain? GetTraceChain(Guid tenantId, string traceId)
    {
        if (tenantId == Guid.Empty || string.IsNullOrWhiteSpace(traceId))
            return null;
        var tenantKey = tenantId.ToString("D");
        var normalized = traceId.Trim();
        using var db = dbFactory.CreateDbContext();
        var rows = db.Set<CloudSecurityEvidenceEntity>().AsNoTracking()
            .Where(x => x.TenantId == tenantKey && (x.TraceId == normalized || x.RequestId == normalized))
            .OrderBy(x => x.OccurredAtUtc)
            .ThenBy(x => x.EventId)
            .ToList();
        return CloudFirewallTrafficStatsAggregator.BuildTraceChain(normalized, rows.Select(FromEntity).ToArray());
    }

    private static IQueryable<CloudSecurityEvidenceEntity> ApplyFilters(
        IQueryable<CloudSecurityEvidenceEntity> source,
        string tenantKey,
        CloudSecurityEvidenceFilter filter)
    {
        var query = source.Where(x => x.TenantId == tenantKey);
        if (!string.IsNullOrWhiteSpace(filter.Capability))
        {
            var cap = filter.Capability.Trim();
            query = query.Where(x => x.Capability == cap);
        }
        if (!string.IsNullOrWhiteSpace(filter.Boundary))
        {
            var bnd = filter.Boundary.Trim();
            query = query.Where(x => x.Boundary == bnd);
        }
        if (filter.Decision is { } decision)
        {
            var decInt = (int)decision;
            query = query.Where(x => x.Decision == decInt);
        }
        if (filter.Outcome is { } outcome)
        {
            var outInt = (int)outcome;
            query = query.Where(x => x.EnforcementOutcome == outInt);
        }
        if (filter.FromUtc is { } fromUtc)
        {
            var from = fromUtc.UtcDateTime;
            query = query.Where(x => x.OccurredAtUtc >= from);
        }
        if (filter.ToUtc is { } toUtc)
        {
            var to = toUtc.UtcDateTime;
            query = query.Where(x => x.OccurredAtUtc < to);
        }
        if (!string.IsNullOrWhiteSpace(filter.TraceId))
        {
            var trace = filter.TraceId.Trim();
            query = query.Where(x => x.TraceId == trace);
        }
        if (!string.IsNullOrWhiteSpace(filter.RequestId))
        {
            var req = filter.RequestId.Trim();
            query = query.Where(x => x.RequestId == req);
        }
        return query;
    }

    private static CloudSecurityEvidenceEntity ToEntity(SecurityEvidenceEvent e) => new()
    {
        TenantId = e.TenantId,
        ApplicationId = e.ApplicationId,
        EventId = e.EventId,
        RequestId = e.RequestId,
        TraceId = e.TraceId,
        OccurredAtUtc = e.OccurredAt.UtcDateTime,
        Capability = e.Capability,
        Boundary = e.Boundary,
        DetectorId = e.DetectorId,
        DetectorVersion = e.DetectorVersion,
        PolicyRevision = e.PolicyRevision,
        InspectionStatus = (int)e.InspectionStatus,
        Decision = (int)e.Decision,
        EnforcementOutcome = (int)e.EnforcementOutcome,
        ReasonCode = e.ReasonCode,
        CategoryCountsJson = JsonSerializer.Serialize(e.CategoryCounts),
        DurationMs = e.DurationMs,
        IntegrityDigest = e.IntegrityDigest,
    };

    private static SecurityEvidenceEvent FromEntity(CloudSecurityEvidenceEntity row)
    {
        Dictionary<string, int>? counts = null;
        if (!string.IsNullOrWhiteSpace(row.CategoryCountsJson) && row.CategoryCountsJson != "{}")
            counts = JsonSerializer.Deserialize<Dictionary<string, int>>(row.CategoryCountsJson);

        return SecurityEvidenceEvent.Create(
            eventId: row.EventId,
            requestId: row.RequestId,
            tenantId: row.TenantId,
            applicationId: row.ApplicationId,
            occurredAt: new DateTimeOffset(DateTime.SpecifyKind(row.OccurredAtUtc, DateTimeKind.Utc)),
            capability: row.Capability,
            boundary: row.Boundary,
            detectorId: row.DetectorId,
            detectorVersion: row.DetectorVersion,
            policyRevision: row.PolicyRevision,
            inspectionStatus: (SecurityInspectionStatus)row.InspectionStatus,
            decision: (SecurityEvidenceDecision)row.Decision,
            enforcementOutcome: (SecurityEnforcementOutcome)row.EnforcementOutcome,
            reasonCode: row.ReasonCode,
            categoryCounts: counts,
            durationMs: row.DurationMs,
            traceId: row.TraceId);
    }
}
