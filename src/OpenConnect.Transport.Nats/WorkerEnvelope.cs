using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenConnect.Transport.Nats;

/// <summary>Validated, metadata-only worker request; task content remains in the referenced payload store.</summary>
public sealed record WorkerEnvelope(string SchemaVersion, Guid MessageId, string TaskId, string Kind,
    DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt, WorkerLease Lease, string PayloadRef, string? CorrelationId = null)
{
    private static readonly Regex KindPattern = new("^[a-z][a-z0-9-]{0,62}$", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly HashSet<string> AllowedRootFields = new(StringComparer.Ordinal)
    {
        "schemaVersion", "messageId", "taskId", "kind", "issuedAt", "expiresAt", "lease", "payloadRef", "correlationId"
    };
    private static readonly HashSet<string> AllowedLeaseFields = new(StringComparer.Ordinal)
    {
        "leaseId", "fencingToken"
    };

    public static WorkerEnvelope Parse(ReadOnlySpan<byte> json)
    {
        using var document = JsonDocument.Parse(json.ToArray());
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new JsonException("Envelope must be an object.");

        foreach (var property in root.EnumerateObject())
        {
            if (!AllowedRootFields.Contains(property.Name))
                throw new JsonException($"Envelope contains an unsupported field '{property.Name}'.");
        }

        var schemaVersion = ReadRequiredString(root, "schemaVersion");
        if (!string.Equals(schemaVersion, "openconnect.v1", StringComparison.Ordinal))
            throw new JsonException("Unsupported envelope version.");

        var messageId = ReadRequiredUuid(root, "messageId");
        var taskId = ReadRequiredString(root, "taskId");
        if (string.IsNullOrWhiteSpace(taskId))
            throw new JsonException("Envelope field 'taskId' must be non-empty.");

        var kind = ReadRequiredString(root, "kind");
        if (!KindPattern.IsMatch(kind))
            throw new JsonException("Envelope field 'kind' does not match required pattern.");

        var issuedAt = ReadRequiredDateTimeOffset(root, "issuedAt");
        var expiresAt = ReadRequiredDateTimeOffset(root, "expiresAt");
        if (expiresAt <= issuedAt)
            throw new JsonException("Envelope field 'expiresAt' must be later than 'issuedAt'.");

        var lease = ReadRequiredLease(root);

        var payloadRef = ReadRequiredString(root, "payloadRef");
        if (string.IsNullOrWhiteSpace(payloadRef) || payloadRef.Length > 2048)
            throw new JsonException("Envelope field 'payloadRef' must be 1..2048 non-whitespace characters.");

        string? correlationId = null;
        if (root.TryGetProperty("correlationId", out var correlationEl))
        {
            if (correlationEl.ValueKind != JsonValueKind.String)
                throw new JsonException("Envelope field 'correlationId' must be a string.");
            correlationId = correlationEl.GetString();
            if (correlationId is not null && correlationId.Length > 128)
                throw new JsonException("Envelope field 'correlationId' exceeds 128 characters.");
        }

        return new WorkerEnvelope(schemaVersion, messageId, taskId, kind, issuedAt, expiresAt, lease, payloadRef, correlationId);
    }

    private static string ReadRequiredString(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.String)
            throw new JsonException($"Envelope field '{name}' is required and must be a string.");
        var value = el.GetString();
        if (string.IsNullOrEmpty(value))
            throw new JsonException($"Envelope field '{name}' must be non-empty.");
        return value;
    }

    private static Guid ReadRequiredUuid(JsonElement obj, string name)
    {
        var raw = ReadRequiredString(obj, name);
        if (!Guid.TryParseExact(raw, "D", out var guid) || guid == Guid.Empty)
            throw new JsonException($"Envelope field '{name}' must be a non-empty UUID.");
        return guid;
    }

    private static DateTimeOffset ReadRequiredDateTimeOffset(JsonElement obj, string name)
    {
        var raw = ReadRequiredString(obj, name);
        if (!DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
            throw new JsonException($"Envelope field '{name}' must be a valid ISO-8601 date-time.");
        return dto;
    }

    private static WorkerLease ReadRequiredLease(JsonElement root)
    {
        if (!root.TryGetProperty("lease", out var leaseEl) || leaseEl.ValueKind != JsonValueKind.Object)
            throw new JsonException("Envelope field 'lease' is required and must be an object.");

        foreach (var property in leaseEl.EnumerateObject())
        {
            if (!AllowedLeaseFields.Contains(property.Name))
                throw new JsonException($"Envelope lease contains an unsupported field '{property.Name}'.");
        }

        var leaseId = ReadRequiredUuid(leaseEl, "leaseId");

        if (!leaseEl.TryGetProperty("fencingToken", out var fencingEl)
            || fencingEl.ValueKind != JsonValueKind.Number
            || !fencingEl.TryGetInt64(out var fencingToken)
            || fencingToken < 1)
        {
            throw new JsonException("Envelope lease field 'fencingToken' is required and must be an integer >= 1.");
        }

        return new WorkerLease(leaseId, fencingToken);
    }
}

public sealed record WorkerLease(Guid LeaseId, long FencingToken);
