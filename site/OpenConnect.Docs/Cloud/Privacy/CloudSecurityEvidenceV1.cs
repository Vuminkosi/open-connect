using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using OpenConnect.Abstractions;
using OpenConnect.Privacy;

namespace OpenConnect.Docs.Cloud;

/// <summary>
/// Strict content-free parser for <c>openconnect.security-evidence.v1</c> payloads.
/// Rejects unknown properties (including any raw PII, prompt, body, header, or secret fields)
/// and binds tenant and application identity strictly from authenticated host/cloud credentials.
/// </summary>
public static class CloudSecurityEvidenceParser
{
    private static readonly HashSet<string> AllowedProperties = new(StringComparer.Ordinal)
    {
        "schemaVersion",
        "eventId",
        "requestId",
        "traceId",
        "occurredAt",
        "capability",
        "boundary",
        "detectorId",
        "detectorVersion",
        "policyRevision",
        "inspectionStatus",
        "decision",
        "enforcementOutcome",
        "reasonCode",
        "categoryCounts",
        "durationMs",
    };

    private static readonly HashSet<string> AllowedCapabilities = new(StringComparer.Ordinal)
    {
        "pii",
        "pii-firewall",
        "malware",
        "image-privacy",
        "prompt-injection",
        "prompt_injection",
        "waf",
        "service-fencing",
        "database-fencing",
        "agent-tool",
    };

    private static readonly HashSet<string> AllowedBoundaries = new(StringComparer.Ordinal)
    {
        "text-ingress",
        "text-egress",
        "upload-release",
        "image-egress",
        "prompt-ingress",
        "agent-chat-client",
        "tool-invocation",
        "tool-result",
        "http-egress",
        "gateway-ingress",
        "database-query",
        "database-command",
    };

    /// <summary>
    /// Parses and validates a content-free <c>openconnect.security-evidence.v1</c> JSON object
    /// and binds it to the authenticated <paramref name="identity"/>.
    /// </summary>
    public static SecurityEvidenceEvent Parse(JsonElement body, CloudCredentialIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (identity.TenantId == Guid.Empty || identity.ApplicationId == Guid.Empty)
            throw new ArgumentException("Authenticated credential identity is invalid.");
        return ParseForBoundIdentity(body, identity.TenantId.ToString("D"), identity.ApplicationId.ToString("D"));
    }

    internal static SecurityEvidenceEvent ParseForBoundIdentity(JsonElement body, string boundTenantId, string boundApplicationId)
    {
        if (string.IsNullOrWhiteSpace(boundTenantId) || string.IsNullOrWhiteSpace(boundApplicationId))
            throw new ArgumentException("Bound tenant and application identifiers are required.");
        if (body.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Security evidence payload must be a JSON object.");

        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in body.EnumerateObject())
        {
            if (!AllowedProperties.Contains(property.Name) || !fields.TryAdd(property.Name, property.Value))
                throw new ArgumentException($"Security evidence contains disallowed or duplicate property '{property.Name}'.");
        }

        try
        {
            if (GetRequiredString(fields, "schemaVersion") != SecurityContractVersions.EvidenceV1)
                throw new ArgumentException("Unsupported security evidence schemaVersion.");

            if (!Guid.TryParseExact(GetRequiredString(fields, "eventId"), "D", out var eventId) || eventId == Guid.Empty)
                throw new ArgumentException("Invalid eventId.");

            var requestIdRaw = GetRequiredString(fields, "requestId");
            if (!Guid.TryParseExact(requestIdRaw, "D", out var requestGuid) || requestGuid == Guid.Empty)
                throw new ArgumentException("Invalid requestId.");

            string? traceId = null;
            if (fields.TryGetValue("traceId", out var traceElement) && traceElement.ValueKind != JsonValueKind.Null)
            {
                if (traceElement.ValueKind != JsonValueKind.String)
                    throw new ArgumentException("Invalid traceId.");
                traceId = traceElement.GetString();
                if (string.IsNullOrEmpty(traceId) || traceId.Length > 128)
                    throw new ArgumentException("Invalid traceId.");
            }

            var occurredAtRaw = GetRequiredString(fields, "occurredAt");
            if (occurredAtRaw.Length > 64 ||
                !DateTimeOffset.TryParse(occurredAtRaw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var occurredAt))
                throw new ArgumentException("Invalid occurredAt timestamp.");

            var capability = GetRequiredString(fields, "capability");
            if (!AllowedCapabilities.Contains(capability))
                throw new ArgumentException("Invalid capability.");

            var boundary = GetRequiredString(fields, "boundary");
            if (!AllowedBoundaries.Contains(boundary))
                throw new ArgumentException("Invalid boundary.");

            var detectorId = GetRequiredString(fields, "detectorId");
            var detectorVersion = GetRequiredString(fields, "detectorVersion");
            var policyRevision = GetRequiredString(fields, "policyRevision");
            var reasonCode = GetRequiredString(fields, "reasonCode");
            if (reasonCode.Length > 64 || !IsLowerReasonCode(reasonCode))
                throw new ArgumentException("Invalid reasonCode.");

            var inspectionStatus = ParseInspectionStatus(GetRequiredString(fields, "inspectionStatus"));
            var decision = ParseDecision(GetRequiredString(fields, "decision"));
            var outcome = ParseOutcome(GetRequiredString(fields, "enforcementOutcome"));

            var counts = ParseCategoryCounts(fields);

            if (!fields.TryGetValue("durationMs", out var durationElement) ||
                durationElement.ValueKind != JsonValueKind.Number ||
                !durationElement.TryGetInt64(out var durationMs) ||
                durationMs is < 0 or > 3_600_000)
                throw new ArgumentException("Invalid durationMs.");

            return SecurityEvidenceEvent.Create(
                eventId: eventId,
                requestId: requestGuid.ToString("D"),
                tenantId: boundTenantId,
                applicationId: boundApplicationId,
                occurredAt: occurredAt.ToUniversalTime(),
                capability: capability,
                boundary: boundary,
                detectorId: detectorId,
                detectorVersion: detectorVersion,
                policyRevision: policyRevision,
                inspectionStatus: inspectionStatus,
                decision: decision,
                enforcementOutcome: outcome,
                reasonCode: reasonCode,
                categoryCounts: counts,
                durationMs: durationMs,
                traceId: traceId);
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException or FormatException or ArgumentOutOfRangeException)
        {
            throw new ArgumentException("Invalid security evidence payload.", ex);
        }
    }

    private static string GetRequiredString(Dictionary<string, JsonElement> fields, string name)
    {
        if (!fields.TryGetValue(name, out var element) || element.ValueKind != JsonValueKind.String)
            throw new ArgumentException($"Missing or invalid '{name}'.");
        var value = element.GetString();
        if (string.IsNullOrEmpty(value))
            throw new ArgumentException($"Empty '{name}'.");
        return value;
    }

    private static SortedDictionary<string, int> ParseCategoryCounts(Dictionary<string, JsonElement> fields)
    {
        if (!fields.TryGetValue("categoryCounts", out var element) || element.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Missing or invalid categoryCounts.");
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var prop in element.EnumerateObject())
        {
            if (counts.Count >= 32 || prop.Name.Length is < 1 or > 64 || !IsCategoryKey(prop.Name))
                throw new ArgumentException("Invalid categoryCounts key.");
            if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetInt32(out var count) || count is < 0 or > 100_000)
                throw new ArgumentException("Invalid categoryCounts value.");
            if (!counts.TryAdd(prop.Name, count))
                throw new ArgumentException("Duplicate categoryCounts key.");
        }
        return counts;
    }

    private static bool IsLowerReasonCode(string value)
    {
        foreach (var ch in value)
        {
            if (ch is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '.' or '-'))
                return false;
        }
        return true;
    }

    private static bool IsCategoryKey(string value)
    {
        foreach (var ch in value)
        {
            if (ch is not ((>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_' or '.' or '-'))
                return false;
        }
        return true;
    }

    private static SecurityInspectionStatus ParseInspectionStatus(string value) => value switch
    {
        "completed" => SecurityInspectionStatus.Completed,
        "partial" => SecurityInspectionStatus.Partial,
        "degraded" => SecurityInspectionStatus.Degraded,
        "unavailable" => SecurityInspectionStatus.Unavailable,
        "failed" => SecurityInspectionStatus.Failed,
        "limit_exceeded" => SecurityInspectionStatus.LimitExceeded,
        "unsupported" => SecurityInspectionStatus.Unsupported,
        "skipped" or "not_run" => SecurityInspectionStatus.NotRun,
        _ => throw new ArgumentException($"Unsupported inspectionStatus '{value}'."),
    };

    private static SecurityEvidenceDecision ParseDecision(string value) => value switch
    {
        "allow" => SecurityEvidenceDecision.Allow,
        "mask" => SecurityEvidenceDecision.Mask,
        "redact" => SecurityEvidenceDecision.Redact,
        "block" => SecurityEvidenceDecision.Block,
        "quarantine" => SecurityEvidenceDecision.Quarantine,
        "review" => SecurityEvidenceDecision.Review,
        "unavailable" => SecurityEvidenceDecision.Unavailable,
        _ => throw new ArgumentException($"Unsupported decision '{value}'."),
    };

    private static SecurityEnforcementOutcome ParseOutcome(string value) => value switch
    {
        "not_executed" => SecurityEnforcementOutcome.NotExecuted,
        "executed" => SecurityEnforcementOutcome.Executed,
        "prevented" => SecurityEnforcementOutcome.Prevented,
        "unknown" => SecurityEnforcementOutcome.Unknown,
        _ => throw new ArgumentException($"Unsupported enforcementOutcome '{value}'."),
    };
}

/// <summary>Filter parameters for tenant-scoped <c>openconnect.security-evidence.v1</c> queries.</summary>
public sealed record CloudSecurityEvidenceFilter(
    string? Capability = null,
    SecurityEvidenceDecision? Decision = null,
    SecurityEnforcementOutcome? Outcome = null,
    DateTimeOffset? FromUtc = null,
    DateTimeOffset? ToUtc = null,
    string? TraceId = null,
    int Skip = 0,
    int Take = 50,
    string? Boundary = null,
    string? RequestId = null,
    DateTimeOffset? CursorOccurredAtUtc = null,
    Guid? CursorEventId = null);

/// <summary>Tenant-scoped page of validated <c>openconnect.security-evidence.v1</c> events.</summary>
public sealed record CloudSecurityEvidencePage(
    IReadOnlyList<SecurityEvidenceEvent> Events,
    int TotalMatching,
    bool HasMore,
    DateTimeOffset? NextCursorOccurredAtUtc = null,
    Guid? NextCursorEventId = null);

/// <summary>Filter for aggregated firewall traffic statistics derived from persisted evidence.</summary>
public sealed record CloudFirewallTrafficStatsFilter(
    string? Capability = null,
    string? Boundary = null,
    DateTimeOffset? FromUtc = null,
    DateTimeOffset? ToUtc = null);

/// <summary>Per-boundary firewall traffic statistics.</summary>
public sealed record FirewallBoundaryTrafficStat(
    string Boundary,
    long Total,
    long Allowed,
    long Blocked,
    long Prevented,
    long Failed,
    long Unknown,
    double AverageDurationMs,
    long MaxDurationMs);

/// <summary>Per-detector firewall traffic statistics.</summary>
public sealed record FirewallDetectorTrafficStat(
    string DetectorId,
    string DetectorVersion,
    string Capability,
    long Total,
    long Blocked,
    long Failed,
    double AverageDurationMs);

/// <summary>Latency histogram buckets for inspected firewall traffic.</summary>
public sealed record FirewallLatencyBuckets(
    long Under10Ms,
    long From10To50Ms,
    long From50To250Ms,
    long From250To1000Ms,
    long Over1000Ms);

/// <summary>Truthful tenant-scoped firewall traffic summary derived strictly from persisted evidence.</summary>
public sealed record CloudFirewallTrafficStats(
    long TotalInspected,
    long Allowed,
    long Masked,
    long Redacted,
    long Blocked,
    long Prevented,
    long Executed,
    long Failed,
    long Unknown,
    long Uncorrelatable,
    string CoverageStatus,
    DateTimeOffset? OldestEventUtc,
    DateTimeOffset? NewestEventUtc,
    IReadOnlyList<FirewallBoundaryTrafficStat> ByBoundary,
    IReadOnlyList<FirewallDetectorTrafficStat> ByDetector,
    FirewallLatencyBuckets LatencyBuckets);

/// <summary>Ordered sanitized chain of firewall events correlated to a single trace or request ID.</summary>
public sealed record CloudFirewallTraceChain(
    string TraceId,
    int EventCount,
    DateTimeOffset? FirstSeenUtc,
    DateTimeOffset? LastSeenUtc,
    long TotalDurationMs,
    bool AnyBlocked,
    bool AnyFailed,
    IReadOnlyList<SecurityEvidenceEvent> Events);

/// <summary>Store for content-free <c>openconnect.security-evidence.v1</c> events with tenant isolation and deduplication.</summary>
public interface ICloudSecurityEvidenceStore : ISecurityEvidenceSink
{
    CloudSecurityEvidencePage Query(Guid tenantId, CloudSecurityEvidenceFilter filter);
    SecurityEvidenceEvent? GetById(Guid tenantId, Guid eventId);
    CloudFirewallTrafficStats GetTrafficStats(Guid tenantId, CloudFirewallTrafficStatsFilter? filter = null);
    CloudFirewallTraceChain? GetTraceChain(Guid tenantId, string traceId);
}

/// <summary>
/// Thread-safe in-memory fallback store for <c>openconnect.security-evidence.v1</c> events.
/// Deduplicates by <c>(TenantId, ApplicationId, EventId)</c> with integrity-digest conflict detection,
/// enforces strict tenant scoping, and supports full pagination beyond 500 events.
/// </summary>
public sealed class CloudSecurityEvidenceStore : ICloudSecurityEvidenceStore
{
    private readonly object _gate = new();
    private readonly Dictionary<(string TenantId, string ApplicationId, Guid EventId), SecurityEvidenceEvent> _index = new();
    private readonly List<SecurityEvidenceEvent> _events = new();

    public ValueTask<SecurityEvidenceRecordResult> RecordAsync(SecurityEvidenceEvent evidence, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        cancellationToken.ThrowIfCancellationRequested();
        var key = (evidence.TenantId, evidence.ApplicationId, evidence.EventId);
        lock (_gate)
        {
            if (_index.TryGetValue(key, out var existing))
            {
                if (!string.Equals(existing.IntegrityDigest, evidence.IntegrityDigest, StringComparison.OrdinalIgnoreCase))
                    return ValueTask.FromResult(new SecurityEvidenceRecordResult(Recorded: false, Deduplicated: false, ReasonCode: "digest_conflict"));
                return ValueTask.FromResult(new SecurityEvidenceRecordResult(Recorded: true, Deduplicated: true, ReasonCode: "duplicate_event"));
            }
            _index[key] = evidence;
            _events.Add(evidence);
        }
        return ValueTask.FromResult(new SecurityEvidenceRecordResult(Recorded: true, Deduplicated: false, ReasonCode: "recorded"));
    }

    public CloudSecurityEvidencePage Query(Guid tenantId, CloudSecurityEvidenceFilter filter)
    {
        if (tenantId == Guid.Empty)
            throw new ArgumentException("TenantId is required.", nameof(tenantId));
        ArgumentNullException.ThrowIfNull(filter);

        var skip = Math.Max(0, filter.Skip);
        var take = Math.Clamp(filter.Take, 1, 100);
        var tenantKey = tenantId.ToString("D");

        SecurityEvidenceEvent[] snapshot;
        lock (_gate)
        {
            snapshot = _events.Where(e => string.Equals(e.TenantId, tenantKey, StringComparison.Ordinal)).ToArray();
        }

        IEnumerable<SecurityEvidenceEvent> filtered = snapshot;
        if (!string.IsNullOrWhiteSpace(filter.Capability))
            filtered = filtered.Where(e => string.Equals(e.Capability, filter.Capability.Trim(), StringComparison.Ordinal));
        if (!string.IsNullOrWhiteSpace(filter.Boundary))
            filtered = filtered.Where(e => string.Equals(e.Boundary, filter.Boundary.Trim(), StringComparison.Ordinal));
        if (filter.Decision is { } decision)
            filtered = filtered.Where(e => e.Decision == decision);
        if (filter.Outcome is { } outcome)
            filtered = filtered.Where(e => e.EnforcementOutcome == outcome);
        if (filter.FromUtc is { } fromUtc)
            filtered = filtered.Where(e => e.OccurredAt >= fromUtc.ToUniversalTime());
        if (filter.ToUtc is { } toUtc)
            filtered = filtered.Where(e => e.OccurredAt < toUtc.ToUniversalTime());
        if (!string.IsNullOrWhiteSpace(filter.TraceId))
            filtered = filtered.Where(e => string.Equals(e.TraceId, filter.TraceId.Trim(), StringComparison.Ordinal));
        if (!string.IsNullOrWhiteSpace(filter.RequestId))
            filtered = filtered.Where(e => string.Equals(e.RequestId, filter.RequestId.Trim(), StringComparison.Ordinal));

        var ordered = filtered
            .OrderByDescending(e => e.OccurredAt)
            .ThenByDescending(e => e.EventId)
            .ToArray();

        IEnumerable<SecurityEvidenceEvent> pagedSource = ordered;
        if (filter.CursorOccurredAtUtc is { } cursorAt)
        {
            var cursorAtUtc = cursorAt.ToUniversalTime();
            var cursorId = filter.CursorEventId ?? Guid.Empty;
            pagedSource = pagedSource.Where(e =>
                e.OccurredAt < cursorAtUtc ||
                (e.OccurredAt == cursorAtUtc && e.EventId.CompareTo(cursorId) < 0));
            skip = 0;
        }

        var pageWindow = pagedSource.Skip(skip).Take(take + 1).ToArray();
        var hasMore = pageWindow.Length > take;
        var pageItems = hasMore ? pageWindow[..take] : pageWindow;
        var last = pageItems.Length > 0 ? pageItems[^1] : null;
        return new CloudSecurityEvidencePage(
            pageItems,
            ordered.Length,
            hasMore,
            hasMore && last is not null ? last.OccurredAt : null,
            hasMore && last is not null ? last.EventId : null);
    }

    public SecurityEvidenceEvent? GetById(Guid tenantId, Guid eventId)
    {
        if (tenantId == Guid.Empty || eventId == Guid.Empty)
            return null;
        var tenantKey = tenantId.ToString("D");
        lock (_gate)
        {
            return _events.FirstOrDefault(e =>
                string.Equals(e.TenantId, tenantKey, StringComparison.Ordinal) && e.EventId == eventId);
        }
    }

    public CloudFirewallTrafficStats GetTrafficStats(Guid tenantId, CloudFirewallTrafficStatsFilter? filter = null)
    {
        if (tenantId == Guid.Empty)
            throw new ArgumentException("TenantId is required.", nameof(tenantId));
        var tenantKey = tenantId.ToString("D");
        SecurityEvidenceEvent[] matching;
        lock (_gate)
        {
            IEnumerable<SecurityEvidenceEvent> query = _events.Where(e => string.Equals(e.TenantId, tenantKey, StringComparison.Ordinal));
            if (filter is not null)
            {
                if (!string.IsNullOrWhiteSpace(filter.Capability))
                    query = query.Where(e => string.Equals(e.Capability, filter.Capability.Trim(), StringComparison.Ordinal));
                if (!string.IsNullOrWhiteSpace(filter.Boundary))
                    query = query.Where(e => string.Equals(e.Boundary, filter.Boundary.Trim(), StringComparison.Ordinal));
                if (filter.FromUtc is { } fromUtc)
                    query = query.Where(e => e.OccurredAt >= fromUtc.ToUniversalTime());
                if (filter.ToUtc is { } toUtc)
                    query = query.Where(e => e.OccurredAt < toUtc.ToUniversalTime());
            }
            matching = query.ToArray();
        }
        return CloudFirewallTrafficStatsAggregator.Aggregate(matching);
    }

    public CloudFirewallTraceChain? GetTraceChain(Guid tenantId, string traceId)
    {
        if (tenantId == Guid.Empty || string.IsNullOrWhiteSpace(traceId))
            return null;
        var tenantKey = tenantId.ToString("D");
        var normalized = traceId.Trim();
        SecurityEvidenceEvent[] matching;
        lock (_gate)
        {
            matching = _events
                .Where(e => string.Equals(e.TenantId, tenantKey, StringComparison.Ordinal) &&
                            (string.Equals(e.TraceId, normalized, StringComparison.Ordinal) ||
                             string.Equals(e.RequestId, normalized, StringComparison.Ordinal)))
                .OrderBy(e => e.OccurredAt)
                .ThenBy(e => e.EventId)
                .ToArray();
        }
        return CloudFirewallTrafficStatsAggregator.BuildTraceChain(normalized, matching);
    }
}

/// <summary>Pure deterministic aggregator for firewall traffic statistics and trace chains.</summary>
public static class CloudFirewallTrafficStatsAggregator
{
    public static CloudFirewallTrafficStats Aggregate(IReadOnlyCollection<SecurityEvidenceEvent> events)
    {
        if (events.Count == 0)
        {
            return new CloudFirewallTrafficStats(
                TotalInspected: 0, Allowed: 0, Masked: 0, Redacted: 0, Blocked: 0,
                Prevented: 0, Executed: 0, Failed: 0, Unknown: 0, Uncorrelatable: 0,
                CoverageStatus: CloudSecurityCoverageClassifier.NoObservations,
                OldestEventUtc: null, NewestEventUtc: null,
                ByBoundary: Array.Empty<FirewallBoundaryTrafficStat>(),
                ByDetector: Array.Empty<FirewallDetectorTrafficStat>(),
                LatencyBuckets: new FirewallLatencyBuckets(0, 0, 0, 0, 0));
        }

        long allowed = 0, masked = 0, redacted = 0, blocked = 0;
        long prevented = 0, executed = 0, failed = 0, unknown = 0, uncorrelatable = 0;
        long b10 = 0, b50 = 0, b250 = 0, b1000 = 0, bOver = 0;
        DateTimeOffset? oldest = null, newest = null;

        var byBoundary = new Dictionary<string, BoundaryAcc>(StringComparer.Ordinal);
        var byDetector = new Dictionary<(string Id, string Version, string Capability), DetectorAcc>();

        foreach (var e in events)
        {
            if (oldest is null || e.OccurredAt < oldest)
                oldest = e.OccurredAt;
            if (newest is null || e.OccurredAt > newest)
                newest = e.OccurredAt;

            var isBlocked = e.Decision is SecurityEvidenceDecision.Block or SecurityEvidenceDecision.Quarantine;
            var isFailed = e.InspectionStatus is SecurityInspectionStatus.Failed or SecurityInspectionStatus.Unavailable or SecurityInspectionStatus.LimitExceeded;
            var isUnknown = e.EnforcementOutcome == SecurityEnforcementOutcome.Unknown;

            switch (e.Decision)
            {
                case SecurityEvidenceDecision.Allow:
                    allowed++;
                    break;
                case SecurityEvidenceDecision.Mask:
                    masked++;
                    break;
                case SecurityEvidenceDecision.Redact:
                    redacted++;
                    break;
                case SecurityEvidenceDecision.Block:
                case SecurityEvidenceDecision.Quarantine:
                    blocked++;
                    break;
            }

            if (e.EnforcementOutcome == SecurityEnforcementOutcome.Prevented)
                prevented++;
            else if (e.EnforcementOutcome == SecurityEnforcementOutcome.Executed)
                executed++;
            if (isFailed)
                failed++;
            if (isUnknown)
                unknown++;
            if (string.IsNullOrWhiteSpace(e.TraceId))
                uncorrelatable++;

            if (e.DurationMs < 10)
                b10++;
            else if (e.DurationMs < 50)
                b50++;
            else if (e.DurationMs < 250)
                b250++;
            else if (e.DurationMs < 1000)
                b1000++;
            else
                bOver++;

            if (!byBoundary.TryGetValue(e.Boundary, out var bAcc))
                byBoundary[e.Boundary] = bAcc = new BoundaryAcc();
            bAcc.Total++;
            if (e.Decision == SecurityEvidenceDecision.Allow)
                bAcc.Allowed++;
            if (isBlocked)
                bAcc.Blocked++;
            if (e.EnforcementOutcome == SecurityEnforcementOutcome.Prevented)
                bAcc.Prevented++;
            if (isFailed)
                bAcc.Failed++;
            if (isUnknown)
                bAcc.Unknown++;
            bAcc.SumDurationMs += e.DurationMs;
            if (e.DurationMs > bAcc.MaxDurationMs)
                bAcc.MaxDurationMs = e.DurationMs;

            var detKey = (e.DetectorId, e.DetectorVersion, e.Capability);
            if (!byDetector.TryGetValue(detKey, out var dAcc))
                byDetector[detKey] = dAcc = new DetectorAcc();
            dAcc.Total++;
            if (isBlocked)
                dAcc.Blocked++;
            if (isFailed)
                dAcc.Failed++;
            dAcc.SumDurationMs += e.DurationMs;
        }

        var boundaryStats = byBoundary
            .OrderByDescending(kv => kv.Value.Total)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new FirewallBoundaryTrafficStat(
                kv.Key,
                kv.Value.Total,
                kv.Value.Allowed,
                kv.Value.Blocked,
                kv.Value.Prevented,
                kv.Value.Failed,
                kv.Value.Unknown,
                Math.Round((double)kv.Value.SumDurationMs / kv.Value.Total, 2),
                kv.Value.MaxDurationMs))
            .ToArray();

        var detectorStats = byDetector
            .OrderByDescending(kv => kv.Value.Total)
            .ThenBy(kv => kv.Key.Id, StringComparer.Ordinal)
            .Select(kv => new FirewallDetectorTrafficStat(
                kv.Key.Id,
                kv.Key.Version,
                kv.Key.Capability,
                kv.Value.Total,
                kv.Value.Blocked,
                kv.Value.Failed,
                Math.Round((double)kv.Value.SumDurationMs / kv.Value.Total, 2)))
            .ToArray();

        var coverageStatus = uncorrelatable > 0
            ? CloudSecurityCoverageClassifier.UnknownCoverage
            : "correlatable";

        return new CloudFirewallTrafficStats(
            TotalInspected: events.Count,
            Allowed: allowed,
            Masked: masked,
            Redacted: redacted,
            Blocked: blocked,
            Prevented: prevented,
            Executed: executed,
            Failed: failed,
            Unknown: unknown,
            Uncorrelatable: uncorrelatable,
            CoverageStatus: coverageStatus,
            OldestEventUtc: oldest,
            NewestEventUtc: newest,
            ByBoundary: boundaryStats,
            ByDetector: detectorStats,
            LatencyBuckets: new FirewallLatencyBuckets(b10, b50, b250, b1000, bOver));
    }

    public static CloudFirewallTraceChain? BuildTraceChain(string traceId, IReadOnlyList<SecurityEvidenceEvent> orderedEvents)
    {
        if (orderedEvents.Count == 0)
            return null;

        long totalDuration = 0;
        var anyBlocked = false;
        var anyFailed = false;
        foreach (var e in orderedEvents)
        {
            totalDuration += e.DurationMs;
            if (e.Decision is SecurityEvidenceDecision.Block or SecurityEvidenceDecision.Quarantine ||
                e.EnforcementOutcome == SecurityEnforcementOutcome.Prevented)
                anyBlocked = true;
            if (e.InspectionStatus is SecurityInspectionStatus.Failed or SecurityInspectionStatus.Unavailable)
                anyFailed = true;
        }

        return new CloudFirewallTraceChain(
            TraceId: traceId,
            EventCount: orderedEvents.Count,
            FirstSeenUtc: orderedEvents[0].OccurredAt,
            LastSeenUtc: orderedEvents[^1].OccurredAt,
            TotalDurationMs: totalDuration,
            AnyBlocked: anyBlocked,
            AnyFailed: anyFailed,
            Events: orderedEvents);
    }

    private sealed class BoundaryAcc
    {
        public long Total, Allowed, Blocked, Prevented, Failed, Unknown, SumDurationMs, MaxDurationMs;
    }

    private sealed class DetectorAcc
    {
        public long Total, Blocked, Failed, SumDurationMs;
    }
}

/// <summary>Tenant-authorized query service for <c>openconnect.security-evidence.v1</c> events.</summary>
public sealed class CloudSecurityEvidenceQueryService(
    ICloudSecurityEvidenceStore store,
    IDbContextFactory<CloudControlPlaneDbContext>? dbFactory = null)
{
    public async Task<bool> IsAuthorizedForTenantAsync(CloudSubject subject, Guid tenantId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subject);
        if (tenantId == Guid.Empty || dbFactory is null)
            return false;

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var role = await db.Memberships.AsNoTracking()
            .Where(item => item.TenantId == tenantId && item.SubjectIssuer == subject.Issuer && item.SubjectId == subject.SubjectId)
            .Select(item => item.Role)
            .SingleOrDefaultAsync(cancellationToken);
        return role is "Owner" or "Administrator" or "SecurityAnalyst";
    }

    public async Task<CloudSecurityEvidencePage?> QueryTenantAsync(
        CloudSubject subject,
        Guid tenantId,
        CloudSecurityEvidenceFilter filter,
        CancellationToken cancellationToken)
    {
        if (!await IsAuthorizedForTenantAsync(subject, tenantId, cancellationToken))
            return null;
        return store.Query(tenantId, filter);
    }

    public async Task<SecurityEvidenceEvent?> GetEventAsync(
        CloudSubject subject,
        Guid tenantId,
        Guid eventId,
        CancellationToken cancellationToken)
    {
        if (!await IsAuthorizedForTenantAsync(subject, tenantId, cancellationToken))
            return null;
        return store.GetById(tenantId, eventId);
    }

    public async Task<CloudFirewallTrafficStats?> GetTrafficStatsAsync(
        CloudSubject subject,
        Guid tenantId,
        CloudFirewallTrafficStatsFilter? filter,
        CancellationToken cancellationToken)
    {
        if (!await IsAuthorizedForTenantAsync(subject, tenantId, cancellationToken))
            return null;
        return store.GetTrafficStats(tenantId, filter);
    }

    public async Task<CloudFirewallTraceChain?> GetTraceChainAsync(
        CloudSubject subject,
        Guid tenantId,
        string traceId,
        CancellationToken cancellationToken)
    {
        if (!await IsAuthorizedForTenantAsync(subject, tenantId, cancellationToken))
            return null;
        return store.GetTraceChain(tenantId, traceId);
    }
}

/// <summary>JSON serialization options for content-free <c>openconnect.security-evidence.v1</c> API responses.</summary>
internal static class CloudSecurityEvidenceJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}
