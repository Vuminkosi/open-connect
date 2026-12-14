using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using OpenConnect.Docs.Cloud;
using Xunit;

namespace OpenConnect.Docs.Tests;

[Collection("Cloud PostgreSQL")]
public sealed class CloudBetaCatalogBootstrapTests
{
    [Fact]
    public void CloudDatabaseMustMatchBeforeBootstrapMutatesAnything()
    {
        static IConfiguration Configuration(string? connection, string? expected = null) =>
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:CloudControlPlane"] = connection,
                ["POSTGRES_CLOUD_DB"] = expected
            }).Build();

        Assert.Null(CloudBetaCatalogBootstrap.ValidateCloudConnection(Configuration(null), required: false));
        Assert.Throws<InvalidOperationException>(() => CloudBetaCatalogBootstrap.ValidateCloudConnection(Configuration(null), required: true));
        Assert.Throws<InvalidOperationException>(() => CloudBetaCatalogBootstrap.ValidateCloudConnection(
            Configuration("Host=localhost;Database=other"), required: false));
        Assert.Equal("Host=localhost;Database=cloud_beta", CloudBetaCatalogBootstrap.ValidateCloudConnection(
            Configuration("Host=localhost;Database=cloud_beta", "cloud_beta"), required: true));
    }

    [Fact]
    public void ApplicationDatabaseMustMatchWhenProvided()
    {
        static IConfiguration Configuration(string? database) =>
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = database is null ? null : $"Host=localhost;Database={database}",
                ["POSTGRES_APP_DB"] = "application_beta"
            }).Build();

        CloudBetaCatalogBootstrap.ValidateApplicationConnection(Configuration(null));
        CloudBetaCatalogBootstrap.ValidateApplicationConnection(Configuration("application_beta"));
        Assert.Throws<InvalidOperationException>(() => CloudBetaCatalogBootstrap.ValidateApplicationConnection(Configuration("wrong")));
    }

    [Fact]
    public void AllModeRejectsConnectionsToAnotherPostgresServer()
    {
        static IConfiguration Configuration(string appHost, string appDatabase = "openconnect_app", string port = "5432") =>
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:CloudControlPlane"] = "Host=postgres;Database=openconnect_cloud",
                ["ConnectionStrings:Default"] = $"Host={appHost};Database={appDatabase}",
                ["POSTGRES_PORT"] = port
            }).Build();

        CloudBetaCatalogBootstrap.ValidateBootstrapDatabaseTargets(Configuration("postgres"));
        Assert.Throws<InvalidOperationException>(() => CloudBetaCatalogBootstrap.ValidateBootstrapDatabaseTargets(Configuration("other")));
        Assert.Throws<InvalidOperationException>(() => CloudBetaCatalogBootstrap.ValidateBootstrapDatabaseTargets(Configuration("postgres", port: "5433")));
        Assert.Throws<InvalidOperationException>(() => CloudBetaCatalogBootstrap.ValidateBootstrapDatabaseTargets(Configuration("postgres", "openconnect_cloud")));
    }

    [Fact]
    public void ManifestMustMatchAllThreeConfiguredDeployments()
    {
        var expected = Expected();
        var records = Records(expected);
        var result = CloudBetaCatalogBootstrap.Parse(JsonSerializer.SerializeToUtf8Bytes(records), expected);
        Assert.Equal(3, result.Count);
        records[0]["modelDigest"] = "sha256:" + new string('f', 64);
        Assert.Throws<InvalidOperationException>(() => CloudBetaCatalogBootstrap.Parse(JsonSerializer.SerializeToUtf8Bytes(records), expected));
    }

    [Fact]
    public void MetaProviderCatalogUsesTheConfiguredContractAndRejectsLocalContract()
    {
        var configured = Expected();
        var meta = configured["inference.chat"] with
        {
            Contract = CloudExternalInferenceApprovals.MetaContract,
            Model = CloudExternalInferenceApprovals.MetaModel,
            Revision = "meta-revision-1"
        };
        var values = new Dictionary<string, string?>
        {
            ["OC_BETA_REGION"] = meta.Region,
            ["CLOUD_INFERENCE_DEPLOYMENT_ID"] = meta.Id.ToString(),
            ["CLOUD_INFERENCE_ENDPOINT_REFERENCE"] = meta.Endpoint,
            ["CLOUD_INFERENCE_CONTRACT_VERSION"] = meta.Contract,
            ["CLOUD_INFERENCE_MODEL_ID"] = meta.Model,
            ["CLOUD_INFERENCE_MODEL_REVISION"] = meta.Revision,
            ["CLOUD_INFERENCE_MODEL_DIGEST"] = meta.Digest,
            ["CLOUD_LIVEUI_DEPLOYMENT_ID"] = configured["inference.liveui"].Id.ToString(),
            ["CLOUD_LIVEUI_ENDPOINT_REFERENCE"] = configured["inference.liveui"].Endpoint,
            ["CLOUD_LIVEUI_MODEL_ID"] = configured["inference.liveui"].Model,
            ["CLOUD_LIVEUI_MODEL_REVISION"] = configured["inference.liveui"].Revision,
            ["CLOUD_LIVEUI_MODEL_SHA256"] = configured["inference.liveui"].Digest[7..],
            ["CLOUD_VOICE_DEPLOYMENT_ID"] = configured["voice.synthesize"].Id.ToString(),
            ["CLOUD_VOICE_ENDPOINT_REFERENCE"] = configured["voice.synthesize"].Endpoint,
            ["OC_KOKORO_MODEL"] = configured["voice.synthesize"].Model,
            ["OC_KOKORO_MODEL_REVISION"] = configured["voice.synthesize"].Revision,
            ["OC_KOKORO_MODEL_DIGEST"] = configured["voice.synthesize"].Digest
        };
        var expected = CloudBetaCatalogBootstrap.Expectations(new ConfigurationBuilder().AddInMemoryCollection(values).Build())
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        Assert.Equal(meta, expected["inference.chat"]);
        var records = Records(expected);
        Assert.Equal(3, CloudBetaCatalogBootstrap.Parse(JsonSerializer.SerializeToUtf8Bytes(records), expected).Count);
        records[0]["contractVersion"] = "v1";
        Assert.Throws<InvalidOperationException>(() => CloudBetaCatalogBootstrap.Parse(JsonSerializer.SerializeToUtf8Bytes(records), expected));
    }

    [Fact]
    public void ManifestRejectsDuplicatesUnknownPropertiesAndInvalidImages()
    {
        var expected = Expected();
        var records = Records(expected);
        records[1]["id"] = records[0]["id"];
        Assert.Throws<InvalidOperationException>(() => CloudBetaCatalogBootstrap.Parse(JsonSerializer.SerializeToUtf8Bytes(records), expected));
        records = Records(expected);
        records[0]["imageDigest"] = "latest";
        Assert.Throws<InvalidOperationException>(() => CloudBetaCatalogBootstrap.Parse(JsonSerializer.SerializeToUtf8Bytes(records), expected));
        records = Records(expected);
        records[0]["tenantId"] = Guid.NewGuid();
        Assert.Throws<InvalidOperationException>(() => CloudBetaCatalogBootstrap.Parse(JsonSerializer.SerializeToUtf8Bytes(records), expected));
        var valid = Encoding.UTF8.GetString(JsonSerializer.SerializeToUtf8Bytes(Records(expected)));
        var duplicate = valid.Replace("\"enabled\":true", "\"enabled\":true,\"enabled\":true", StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => CloudBetaCatalogBootstrap.Parse(Encoding.UTF8.GetBytes(duplicate), expected));
    }

    [CloudPostgresFact]
    public Task InsertIsIdempotentAndConflictsDoNotOverwriteExistingDeployments() => VerifyCatalogPersistenceAsync(meta: false);

    [CloudPostgresFact]
    public Task MetaCatalogIsIdempotentAndDoesNotOverwriteExistingDeployments() => VerifyCatalogPersistenceAsync(meta: true);

    private static async Task VerifyCatalogPersistenceAsync(bool meta)
    {
        var options = new DbContextOptionsBuilder<CloudControlPlaneDbContext>()
            .UseNpgsql(Environment.GetEnvironmentVariable("OPENCONNECT_CLOUD_TEST_DATABASE")).Options;
        var expected = Expected();
        if (meta)
            expected["inference.chat"] = expected["inference.chat"] with
            {
                Contract = CloudExternalInferenceApprovals.MetaContract,
                Model = CloudExternalInferenceApprovals.MetaModel,
                Revision = "meta-revision-1"
            };
        // Endpoint references are unique in the disposable database across test runs.
        var suffix = Guid.NewGuid().ToString("N");
        expected = expected.ToDictionary(pair => pair.Key, pair => pair.Value with { Endpoint = pair.Value.Endpoint + "-" + suffix }, StringComparer.Ordinal);
        var records = CloudBetaCatalogBootstrap.Parse(JsonSerializer.SerializeToUtf8Bytes(Records(expected)), expected);
        await using (var db = new CloudControlPlaneDbContext(options))
        {
            await db.Database.MigrateAsync();
            await CloudBetaCatalogBootstrap.ApplyAsync(db, records, CancellationToken.None);
        }
        await using (var db = new CloudControlPlaneDbContext(options))
            await CloudBetaCatalogBootstrap.ApplyAsync(db, records, CancellationToken.None);
        records[0].ImageDigest = "sha256:" + new string('e', 64);
        await using (var db = new CloudControlPlaneDbContext(options))
            await CloudBetaCatalogBootstrap.ApplyAsync(db, records, CancellationToken.None);
        await using (var db = new CloudControlPlaneDbContext(options))
            await CloudBetaCatalogBootstrap.ApplyAsync(db, records, CancellationToken.None);
        await using (var db = new CloudControlPlaneDbContext(options))
        {
            var upgraded = await db.WorkerDeployments.SingleAsync(item => item.Id == records[0].Id);
            Assert.Equal("sha256:" + new string('e', 64), upgraded.ImageDigest);
            Assert.Equal(2, upgraded.Revision);
            Assert.Single(await db.AuditEvents.Where(item => item.ResourceId == records[0].Id.ToString("D") &&
                item.Action == "deployment.bootstrap.image-update").ToListAsync());
        }
        records[0].ImageDigest = "sha256:" + new string('d', 64);
        await using (var db = new CloudControlPlaneDbContext(options))
            await CloudBetaCatalogBootstrap.ApplyAsync(db, records, CancellationToken.None);
        await using (var db = new CloudControlPlaneDbContext(options))
        {
            var rolledBack = await db.WorkerDeployments.SingleAsync(item => item.Id == records[0].Id);
            Assert.Equal("sha256:" + new string('d', 64), rolledBack.ImageDigest);
            Assert.Equal(3, rolledBack.Revision);
        }
        records[0].ImageDigest = "sha256:" + new string('e', 64);
        await using (var db = new CloudControlPlaneDbContext(options))
            await CloudBetaCatalogBootstrap.ApplyAsync(db, records, CancellationToken.None);
        records[0].ModelRevision = "different-model-revision";
        await using (var db = new CloudControlPlaneDbContext(options))
            await Assert.ThrowsAsync<InvalidOperationException>(() => CloudBetaCatalogBootstrap.ApplyAsync(db, records, CancellationToken.None));
        await using (var db = new CloudControlPlaneDbContext(options))
        {
            var ids = expected.Values.Select(item => item.Id).ToArray();
            var persisted = await db.WorkerDeployments.Where(item => ids.Contains(item.Id)).ToListAsync();
            Assert.Equal(3, persisted.Count);
            Assert.Equal("sha256:" + new string('e', 64), persisted.Single(item => item.Id == records[0].Id).ImageDigest);
            Assert.All(persisted.Where(item => item.Id != records[0].Id), item => Assert.Equal("sha256:" + new string('d', 64), item.ImageDigest));
            if (meta)
            {
                var inference = Assert.Single(persisted, item => item.CapabilityId == "inference.chat");
                Assert.Equal(CloudExternalInferenceApprovals.MetaModel, inference.ModelId);
                Assert.Equal(CloudExternalInferenceApprovals.MetaContract, inference.ContractVersion);
                Assert.Equal(expected["inference.chat"].Digest, inference.ModelDigest);
            }
            var resources = ids.Select(id => id.ToString("D")).ToArray();
            Assert.Equal(6, await db.AuditEvents.CountAsync(item => item.SubjectIssuer == "urn:openconnect:bootstrap" && resources.Contains(item.ResourceId!)));
        }
        records[0].ModelRevision = expected[records[0].CapabilityId].Revision;
        await using (var db = new CloudControlPlaneDbContext(options))
        {
            var modified = await db.WorkerDeployments.SingleAsync(item => item.Id == records[0].Id);
            modified.Revision++;
            db.AuditEvents.Add(new CloudAuditEvent
            {
                Id = Guid.NewGuid(),
                SubjectIssuer = "operator",
                SubjectId = "operator",
                ActorRole = "PlatformOperator",
                Action = "deployment.write",
                ResourceId = records[0].Id.ToString("D"),
                Outcome = "succeeded",
                TraceId = Guid.NewGuid().ToString("N"),
                OccurredAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }
        records[0].ImageDigest = "sha256:" + new string('f', 64);
        await using (var db = new CloudControlPlaneDbContext(options))
            await Assert.ThrowsAsync<InvalidOperationException>(() => CloudBetaCatalogBootstrap.ApplyAsync(db, records, CancellationToken.None));
        await using (var db = new CloudControlPlaneDbContext(options))
            Assert.Equal("sha256:" + new string('e', 64), (await db.WorkerDeployments.SingleAsync(item => item.Id == records[0].Id)).ImageDigest);
    }

    [Fact]
    public void ExpectationsRejectMissingOrInvalidConfiguredIdentity()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["CLOUD_INFERENCE_DEPLOYMENT_ID"] = "not-a-guid" }).Build();
        Assert.Throws<InvalidOperationException>(() => CloudBetaCatalogBootstrap.Expectations(configuration));
    }

    private static Dictionary<string, CloudBetaCatalogBootstrap.Expected> Expected() => new(StringComparer.Ordinal)
    {
        ["inference.chat"] = new(Guid.NewGuid(), "inference", "region-a", "v1", "model-a", "rev-a", "sha256:" + new string('a', 64)),
        ["inference.liveui"] = new(Guid.NewGuid(), "liveui", "region-a", "v1", "model-b", "rev-b", "sha256:" + new string('b', 64)),
        ["voice.synthesize"] = new(Guid.NewGuid(), "voice", "region-a", "v1", "model-c", "rev-c", "sha256:" + new string('c', 64))
    };

    private static Dictionary<string, object?>[] Records(Dictionary<string, CloudBetaCatalogBootstrap.Expected> expected) =>
        expected.Select(pair => new Dictionary<string, object?>
        {
            ["id"] = pair.Value.Id,
            ["capabilityId"] = pair.Key,
            ["endpointReference"] = pair.Value.Endpoint,
            ["transport"] = "https-mtls",
            ["region"] = pair.Value.Region,
            ["contractVersion"] = pair.Value.Contract,
            ["modelId"] = pair.Value.Model,
            ["modelRevision"] = pair.Value.Revision,
            ["modelDigest"] = pair.Value.Digest,
            ["imageDigest"] = "sha256:" + new string('d', 64),
            ["concurrencyLimit"] = 1,
            ["enabled"] = true
        }).ToArray();
}
