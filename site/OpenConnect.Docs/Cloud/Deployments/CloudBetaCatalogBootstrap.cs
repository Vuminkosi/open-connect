using System.Data;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;

namespace OpenConnect.Docs.Cloud;

// Bootstrap registers operator-supplied deployment inventory only. It never grants tenant access.
internal static class CloudBetaCatalogBootstrap
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private static readonly HashSet<string> Fields = new(StringComparer.Ordinal)
    {
        "id", "capabilityId", "endpointReference", "transport", "region", "contractVersion",
        "modelId", "modelRevision", "modelDigest", "imageDigest", "concurrencyLimit", "enabled"
    };

    internal sealed record Expected(Guid Id, string Endpoint, string Region, string Contract,
        string Model, string Revision, string Digest);

    internal static string? ValidateCloudConnection(IConfiguration configuration, bool required)
    {
        var connection = configuration.GetConnectionString("CloudControlPlane");
        if (string.IsNullOrWhiteSpace(connection))
        {
            if (required)
                throw new InvalidOperationException("Beta catalog bootstrap requires a Cloud database connection.");
            return null;
        }

        var expectedDatabase = configuration["POSTGRES_CLOUD_DB"] ?? "openconnect_cloud";
        if (!string.Equals(new Npgsql.NpgsqlConnectionStringBuilder(connection).Database, expectedDatabase, StringComparison.Ordinal))
            throw new InvalidOperationException("Beta catalog database does not match the configured Cloud database.");
        return connection;
    }

    internal static void ValidateApplicationConnection(IConfiguration configuration)
    {
        var connection = configuration.GetConnectionString("Default");
        if (string.IsNullOrWhiteSpace(connection))
            return;
        var expectedDatabase = configuration["POSTGRES_APP_DB"] ?? "openconnect_app";
        if (!string.Equals(new Npgsql.NpgsqlConnectionStringBuilder(connection).Database, expectedDatabase, StringComparison.Ordinal))
            throw new InvalidOperationException("Beta application database does not match the configured application database.");
    }

    internal static void ValidateBootstrapDatabaseTargets(IConfiguration configuration)
    {
        var cloud = ValidateCloudConnection(configuration, required: true)!;
        var application = configuration.GetConnectionString("Default");
        if (string.IsNullOrWhiteSpace(application))
            throw new InvalidOperationException("Beta bootstrap requires an application database connection.");
        ValidateApplicationConnection(configuration);
        var cloudTarget = new Npgsql.NpgsqlConnectionStringBuilder(cloud);
        var appTarget = new Npgsql.NpgsqlConnectionStringBuilder(application);
        var host = configuration["POSTGRES_HOST"] ?? "postgres";
        var portValue = configuration["POSTGRES_PORT"] ?? "5432";
        if (!int.TryParse(portValue, out var port) || port is < 1 or > 65535 ||
            !string.Equals(cloudTarget.Host, host, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(appTarget.Host, host, StringComparison.OrdinalIgnoreCase) ||
            cloudTarget.Port != port || appTarget.Port != port ||
            string.Equals(cloudTarget.Database, appTarget.Database, StringComparison.Ordinal))
            throw new InvalidOperationException("Beta bootstrap database targets do not match the configured PostgreSQL server.");
    }

    internal static IReadOnlyDictionary<string, Expected> Expectations(IConfiguration configuration)
    {
        string Required(string key) => configuration[key] is { Length: > 0 } value
            ? value : throw new InvalidOperationException("Beta catalog configuration is incomplete.");
        string Value(string key, string fallback) => configuration[key] is { Length: > 0 } value ? value : fallback;
        Guid Id(string key) => Guid.TryParse(Required(key), out var id) && id != Guid.Empty
            ? id : throw new InvalidOperationException("Beta catalog deployment identity is invalid.");
        var region = Value("OC_BETA_REGION", "eu-west-1");
        return new Dictionary<string, Expected>(StringComparer.Ordinal)
        {
            ["inference.chat"] = new(Id("CLOUD_INFERENCE_DEPLOYMENT_ID"), Value("CLOUD_INFERENCE_ENDPOINT_REFERENCE", "beta-inference-primary"),
                region, Value("CLOUD_INFERENCE_CONTRACT_VERSION", "v1"), Required("CLOUD_INFERENCE_MODEL_ID"),
                Required("CLOUD_INFERENCE_MODEL_REVISION"), Required("CLOUD_INFERENCE_MODEL_DIGEST")),
            ["inference.liveui"] = new(Id("CLOUD_LIVEUI_DEPLOYMENT_ID"), Value("CLOUD_LIVEUI_ENDPOINT_REFERENCE", "beta-liveui-primary"),
                region, Value("CLOUD_LIVEUI_CONTRACT_VERSION", "v1"), Required("CLOUD_LIVEUI_MODEL_ID"),
                Required("CLOUD_LIVEUI_MODEL_REVISION"), "sha256:" + Required("CLOUD_LIVEUI_MODEL_SHA256")),
            ["voice.synthesize"] = new(Id("CLOUD_VOICE_DEPLOYMENT_ID"), Value("CLOUD_VOICE_ENDPOINT_REFERENCE", "beta-voice-primary"),
                region, Value("CLOUD_VOICE_CONTRACT_VERSION", "v1"), Value("OC_KOKORO_MODEL", "hexgrad/Kokoro-82M"),
                Required("OC_KOKORO_MODEL_REVISION"), Required("OC_KOKORO_MODEL_DIGEST"))
        };
    }

    internal static IReadOnlyList<CloudWorkerDeployment> Parse(ReadOnlyMemory<byte> json,
        IReadOnlyDictionary<string, Expected> expected)
    {
        if (json.Length is < 2 or > 32768 || expected.Count != 3)
            throw new InvalidOperationException("Beta catalog manifest is invalid.");
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 5 });
            if (document.RootElement.ValueKind != JsonValueKind.Array || document.RootElement.GetArrayLength() != 3)
                throw new InvalidOperationException("Beta catalog manifest is invalid.");
            var result = new List<CloudWorkerDeployment>(3);
            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object)
                    throw new InvalidOperationException("Beta catalog manifest is invalid.");
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                    if (!Fields.Contains(property.Name) || !names.Add(property.Name))
                        throw new InvalidOperationException("Beta catalog manifest is invalid.");
                if (!names.SetEquals(Fields))
                    throw new InvalidOperationException("Beta catalog manifest is invalid.");
                var item = element.Deserialize<CloudWorkerDeployment>(JsonOptions);
                if (item is null || !CloudDeploymentRegistry.ValidDeployment(item) || !item.Enabled ||
                    item.ImageDigest == "sha256:" + new string('0', 64) || item.ModelDigest == "sha256:" + new string('0', 64) ||
                    item.ModelId is null || !System.Text.RegularExpressions.Regex.IsMatch(item.ModelId, "^[A-Za-z0-9][A-Za-z0-9._:/-]{0,255}$") ||
                    !expected.TryGetValue(item.CapabilityId, out var match) || item.Id != match.Id ||
                    item.EndpointReference != match.Endpoint || item.Region != match.Region || item.ContractVersion != match.Contract ||
                    item.ModelId != match.Model || item.ModelRevision != match.Revision || item.ModelDigest != match.Digest)
                    throw new InvalidOperationException("Beta catalog manifest does not match configured workers.");
                result.Add(item);
            }
            if (result.Select(item => item.Id).Distinct().Count() != 3 ||
                result.Select(item => item.CapabilityId).Distinct(StringComparer.Ordinal).Count() != 3 ||
                result.Select(item => item.EndpointReference).Distinct(StringComparer.Ordinal).Count() != 3)
                throw new InvalidOperationException("Beta catalog manifest contains duplicate deployments.");
            return result;
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("Beta catalog manifest is invalid.", exception);
        }
    }

    internal static async Task ApplyAsync(CloudControlPlaneDbContext db,
        IReadOnlyList<CloudWorkerDeployment> deployments, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var ids = deployments.Select(item => item.Id).ToArray();
        var endpoints = deployments.Select(item => item.EndpointReference).ToArray();
        var capabilities = deployments.Select(item => item.CapabilityId).ToArray();
        var count = await db.Capabilities.CountAsync(item => capabilities.Contains(item.Id), cancellationToken);
        if (count != deployments.Count)
            throw new InvalidOperationException("Required Cloud capabilities are unavailable.");
        var existing = await db.WorkerDeployments.Where(item => ids.Contains(item.Id) || endpoints.Contains(item.EndpointReference))
            .ToListAsync(cancellationToken);
        foreach (var item in deployments)
        {
            var current = existing.SingleOrDefault(value => value.Id == item.Id);
            if (existing.Any(value => value.EndpointReference == item.EndpointReference && value.Id != item.Id))
                throw new InvalidOperationException("Existing deployment conflicts with the beta manifest.");
            if (current is not null)
            {
                if (Same(current, item))
                    continue;
                if (!SameExceptImage(current, item) || current.Revision == long.MaxValue)
                    throw new InvalidOperationException("Existing deployment conflicts with the beta manifest.");
                var resourceId = item.Id.ToString("D");
                var writes = await db.AuditEvents.Where(audit => audit.ResourceId == resourceId && audit.Outcome == "succeeded" &&
                    (audit.Action == "deployment.bootstrap" || audit.Action == "deployment.bootstrap.image-update" || audit.Action == "deployment.write"))
                    .ToListAsync(cancellationToken);
                if (writes.Count != current.Revision || writes.Any(audit => audit.SubjectIssuer != "urn:openconnect:bootstrap" ||
                    audit.SubjectId != "beta-catalog" || audit.Action == "deployment.write") ||
                    writes.Count(audit => audit.Action == "deployment.bootstrap") != 1)
                    throw new InvalidOperationException("Existing deployment conflicts with the beta manifest.");
                current.ImageDigest = item.ImageDigest;
                current.Revision++;
                db.AuditEvents.Add(BootstrapAudit(item.Id, "deployment.bootstrap.image-update"));
                continue;
            }
            item.Revision = 1;
            db.WorkerDeployments.Add(item);
            db.AuditEvents.Add(BootstrapAudit(item.Id, "deployment.bootstrap"));
        }
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static CloudAuditEvent BootstrapAudit(Guid id, string action) => new()
    {
        Id = Guid.NewGuid(),
        SubjectIssuer = "urn:openconnect:bootstrap",
        SubjectId = "beta-catalog",
        ActorRole = "PlatformOperator",
        Action = action,
        ResourceId = id.ToString("D"),
        Outcome = "succeeded",
        TraceId = Guid.NewGuid().ToString("N"),
        OccurredAt = DateTimeOffset.UtcNow
    };

    private static bool Same(CloudWorkerDeployment left, CloudWorkerDeployment right) =>
        SameExceptImage(left, right) && left.ImageDigest == right.ImageDigest;

    private static bool SameExceptImage(CloudWorkerDeployment left, CloudWorkerDeployment right) =>
        left.Id == right.Id && left.CapabilityId == right.CapabilityId && left.EndpointReference == right.EndpointReference &&
        left.Transport == right.Transport && left.Region == right.Region && left.ContractVersion == right.ContractVersion &&
        left.ModelId == right.ModelId && left.ModelRevision == right.ModelRevision && left.ModelDigest == right.ModelDigest &&
        left.ConcurrencyLimit == right.ConcurrencyLimit && left.Enabled == right.Enabled;
}
