using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenConnect.Transport.Nats;
using Xunit;

namespace OpenConnect.Contracts.Tests;

/// <summary>
/// Contract conformance tests for <see cref="WorkerEnvelope.Parse"/> against
/// <c>contracts/jsonschema/worker-envelope.json</c> and the canonical valid/invalid fixtures (#109).
/// </summary>
public sealed class WorkerEnvelopeContractTests
{
    private static readonly string RepositoryRoot = FindRepositoryRoot();

    [Fact]
    public void ValidFixture_IsAcceptedByWorkerEnvelopeParse()
    {
        var path = Path.Combine(RepositoryRoot, "contracts", "fixtures", "valid", "worker-envelope.json");
        var bytes = File.ReadAllBytes(path);

        var envelope = WorkerEnvelope.Parse(bytes);

        Assert.Equal("openconnect.v1", envelope.SchemaVersion);
        Assert.NotEqual(Guid.Empty, envelope.MessageId);
        Assert.NotEmpty(envelope.TaskId);
        Assert.NotNull(envelope.Lease);
        Assert.True(envelope.Lease.FencingToken >= 1);
        Assert.True(envelope.ExpiresAt > envelope.IssuedAt);
    }

    [Fact]
    public void InvalidFixture_ThrowsJsonException()
    {
        var path = Path.Combine(RepositoryRoot, "contracts", "fixtures", "invalid", "worker-envelope.json");
        var bytes = File.ReadAllBytes(path);

        Assert.Throws<JsonException>(() => WorkerEnvelope.Parse(bytes));
    }

    [Theory]
    [InlineData("omit_lease")]
    [InlineData("omit_schemaVersion")]
    [InlineData("omit_issuedAt")]
    [InlineData("omit_expiresAt")]
    [InlineData("invalid_kind_uppercase")]
    [InlineData("invalid_kind_spaces")]
    [InlineData("invalid_kind_too_long")]
    [InlineData("correlationId_too_long")]
    [InlineData("lease_additional_property")]
    [InlineData("lease_wrong_case")]
    [InlineData("root_wrong_case")]
    [InlineData("lease_fencingToken_zero")]
    [InlineData("lease_fencingToken_float")]
    public void PerFieldNegativeCases_ThrowJsonExceptionOnly(string caseName)
    {
        var path = Path.Combine(RepositoryRoot, "contracts", "fixtures", "valid", "worker-envelope.json");
        var node = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8))!.AsObject();

        switch (caseName)
        {
            case "omit_lease":
                node.Remove("lease");
                break;
            case "omit_schemaVersion":
                node.Remove("schemaVersion");
                break;
            case "omit_issuedAt":
                node.Remove("issuedAt");
                break;
            case "omit_expiresAt":
                node.Remove("expiresAt");
                break;
            case "invalid_kind_uppercase":
                node["kind"] = "Classification";
                break;
            case "invalid_kind_spaces":
                node["kind"] = "bad kind";
                break;
            case "invalid_kind_too_long":
                node["kind"] = "a" + new string('b', 63);
                break;
            case "correlationId_too_long":
                node["correlationId"] = new string('c', 129);
                break;
            case "lease_additional_property":
                node["lease"]!.AsObject()["extra"] = 1;
                break;
            case "lease_wrong_case":
                var leaseObj = node["lease"]!.AsObject();
                var leaseId = leaseObj["leaseId"]!.GetValue<string>();
                leaseObj.Remove("leaseId");
                leaseObj["LeaseId"] = leaseId;
                break;
            case "root_wrong_case":
                var kind = node["kind"]!.GetValue<string>();
                node.Remove("kind");
                node["Kind"] = kind;
                break;
            case "lease_fencingToken_zero":
                node["lease"]!.AsObject()["fencingToken"] = 0;
                break;
            case "lease_fencingToken_float":
                node["lease"]!.AsObject()["fencingToken"] = 1.5;
                break;
            default:
                throw new InvalidOperationException($"Unknown case: {caseName}");
        }

        var bytes = Encoding.UTF8.GetBytes(node.ToJsonString());
        Assert.Throws<JsonException>(() => WorkerEnvelope.Parse(bytes));
    }

    private static string FindRepositoryRoot()
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 8; i++)
        {
            if (File.Exists(Path.Combine(dir, "contracts", "fixtures", "valid", "worker-envelope.json")))
                return dir;
            dir = Directory.GetParent(dir)?.FullName ?? dir;
        }
        return AppContext.BaseDirectory;
    }
}
