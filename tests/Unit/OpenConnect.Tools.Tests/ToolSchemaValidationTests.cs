using System.Text;
using System.Text.Json;
using OpenConnect.Abstractions;
using OpenConnect.Tools;
using Xunit;

namespace OpenConnect.Tools.Tests;

public sealed class ToolSchemaValidationTests
{
    private static readonly AgentId Agent = new("agent");
    private static readonly ToolId Tool = new("validated_tool");
    private static readonly PrincipalId Principal = new(Ulid.NewUlid());
    private static readonly TenantId Tenant = new(Ulid.NewUlid());
    private static readonly TaskId TaskId = new(Ulid.NewUlid());

    [Fact]
    public async Task TypeArray_NullableString_And_RootObjectArray_ValidateWithoutInvalidOperationException()
    {
        const string schema = """
        {
            "type": ["object"],
            "properties": {
                "note": { "type": ["string", "null"] }
            },
            "required": ["note"],
            "additionalProperties": false
        }
        """;

        var broker = CreateBroker(schema);
        var request = new ToolAccessRequest(Agent, Tool, Principal, Tenant, TaskId);

        using var stringArgs = JsonDocument.Parse("""{"note":"hello"}""");
        await broker.InvokeAsync(request, stringArgs.RootElement);

        using var nullArgs = JsonDocument.Parse("""{"note":null}""");
        await broker.InvokeAsync(request, nullArgs.RootElement);

        using var intArgs = JsonDocument.Parse("""{"note":42}""");
        await Assert.ThrowsAsync<ToolValidationException>(async () =>
            await broker.InvokeAsync(request, intArgs.RootElement));
    }

    [Fact]
    public async Task Enum_And_Const_Constraints_AreEnforced()
    {
        const string schema = """
        {
            "type": "object",
            "properties": {
                "mode": { "type": "string", "enum": ["read"] },
                "version": { "const": 2 }
            },
            "required": ["mode"],
            "additionalProperties": false
        }
        """;

        var broker = CreateBroker(schema);
        var request = new ToolAccessRequest(Agent, Tool, Principal, Tenant, TaskId);

        using var valid = JsonDocument.Parse("""{"mode":"read","version":2}""");
        await broker.InvokeAsync(request, valid.RootElement);

        using var invalidEnum = JsonDocument.Parse("""{"mode":"delete"}""");
        await Assert.ThrowsAsync<ToolValidationException>(async () =>
            await broker.InvokeAsync(request, invalidEnum.RootElement));

        using var invalidConst = JsonDocument.Parse("""{"mode":"read","version":3}""");
        await Assert.ThrowsAsync<ToolValidationException>(async () =>
            await broker.InvokeAsync(request, invalidConst.RootElement));
    }

    [Fact]
    public async Task NestedObject_And_ArrayItems_Constraints_AreEnforced()
    {
        const string schema = """
        {
            "type": "object",
            "properties": {
                "filter": {
                    "type": "object",
                    "properties": {
                        "field": { "type": "string", "minLength": 1 },
                        "tags": {
                            "type": "array",
                            "minItems": 1,
                            "maxItems": 2,
                            "items": { "type": "string", "pattern": "^[a-z]+$" }
                        }
                    },
                    "required": ["field"],
                    "additionalProperties": false
                }
            },
            "required": ["filter"],
            "additionalProperties": false
        }
        """;

        var broker = CreateBroker(schema);
        var request = new ToolAccessRequest(Agent, Tool, Principal, Tenant, TaskId);

        using var valid = JsonDocument.Parse("""{"filter":{"field":"status","tags":["open","urgent"]}}""");
        await broker.InvokeAsync(request, valid.RootElement);

        using var missingNestedRequired = JsonDocument.Parse("""{"filter":{"tags":["open"]}}""");
        await Assert.ThrowsAsync<ToolValidationException>(async () =>
            await broker.InvokeAsync(request, missingNestedRequired.RootElement));

        using var extraNestedProperty = JsonDocument.Parse("""{"filter":{"field":"status","extra":1}}""");
        await Assert.ThrowsAsync<ToolValidationException>(async () =>
            await broker.InvokeAsync(request, extraNestedProperty.RootElement));

        using var invalidArrayItem = JsonDocument.Parse("""{"filter":{"field":"status","tags":["BAD123"]}}""");
        await Assert.ThrowsAsync<ToolValidationException>(async () =>
            await broker.InvokeAsync(request, invalidArrayItem.RootElement));

        using var tooManyItems = JsonDocument.Parse("""{"filter":{"field":"status","tags":["a","b","c"]}}""");
        await Assert.ThrowsAsync<ToolValidationException>(async () =>
            await broker.InvokeAsync(request, tooManyItems.RootElement));
    }

    [Fact]
    public async Task String_And_Number_Bounds_AreEnforced()
    {
        const string schema = """
        {
            "type": "object",
            "properties": {
                "code": { "type": "string", "minLength": 2, "maxLength": 4, "pattern": "^[A-Z]+$" },
                "limit": { "type": "integer", "minimum": 1, "maximum": 10 },
                "ratio": { "type": "number", "exclusiveMinimum": 0, "exclusiveMaximum": 1 }
            },
            "additionalProperties": false
        }
        """;

        var broker = CreateBroker(schema);
        var request = new ToolAccessRequest(Agent, Tool, Principal, Tenant, TaskId);

        using var valid = JsonDocument.Parse("""{"code":"ABC","limit":5,"ratio":0.5}""");
        await broker.InvokeAsync(request, valid.RootElement);

        using var tooShort = JsonDocument.Parse("""{"code":"A"}""");
        await Assert.ThrowsAsync<ToolValidationException>(async () => await broker.InvokeAsync(request, tooShort.RootElement));

        using var tooLong = JsonDocument.Parse("""{"code":"ABCDE"}""");
        await Assert.ThrowsAsync<ToolValidationException>(async () => await broker.InvokeAsync(request, tooLong.RootElement));

        using var belowMin = JsonDocument.Parse("""{"limit":0}""");
        await Assert.ThrowsAsync<ToolValidationException>(async () => await broker.InvokeAsync(request, belowMin.RootElement));

        using var aboveMax = JsonDocument.Parse("""{"limit":11}""");
        await Assert.ThrowsAsync<ToolValidationException>(async () => await broker.InvokeAsync(request, aboveMax.RootElement));

        using var atExclusiveMin = JsonDocument.Parse("""{"ratio":0}""");
        await Assert.ThrowsAsync<ToolValidationException>(async () => await broker.InvokeAsync(request, atExclusiveMin.RootElement));

        using var atExclusiveMax = JsonDocument.Parse("""{"ratio":1}""");
        await Assert.ThrowsAsync<ToolValidationException>(async () => await broker.InvokeAsync(request, atExclusiveMax.RootElement));
    }

    [Theory]
    [InlineData("""{"type":"object","properties":{"x":{"$ref":"#/defs/a"}}}""")]
    [InlineData("""{"type":"object","properties":{"x":{"oneOf":[{"type":"string"}]}}}""")]
    [InlineData("""{"type":"object","properties":{"x":{"anyOf":[{"type":"string"}]}}}""")]
    [InlineData("""{"type":"object","required":[123]}""")]
    [InlineData("""{"type":"object","required":[null]}""")]
    public void UnsupportedKeywords_Or_NonStringRequired_AreRejectedAtRegistration(string invalidSchema)
    {
        var auth = new ToolAuthorizationService(new AllowAllPolicy());
        var catalog = new ToolCatalog(auth);

        Assert.Throws<ArgumentException>(() =>
            catalog.Register(
                new ToolRegistration(new ToolDescriptor(Tool, "Invalid", Agent), invalidSchema, (_, _) => default),
                [Agent]));
    }

    [Fact]
    public async Task ValidateOutput_Enforces_MaxOutputBytes_In_Utf8_Bytes()
    {
        const string schema = """{"type":"object"}""";
        // Each '€' is 1 UTF-16 char but 3 UTF-8 bytes.
        // JSON raw text: {"s":"€€€€€"} -> 13 UTF-16 chars, 23 UTF-8 bytes.
        var multiByteOutput = JsonDocument.Parse("""{"s":"€€€€€"}""").RootElement.Clone();
        var raw = multiByteOutput.GetRawText();
        Assert.True(raw.Length <= 16);
        Assert.True(Encoding.UTF8.GetByteCount(raw) > 16);

        var auth = new ToolAuthorizationService(new AllowAllPolicy());
        var catalog = new ToolCatalog(auth);
        catalog.Register(
            new ToolRegistration(new ToolDescriptor(Tool, "MultiByte", Agent), schema, (_, _) => ValueTask.FromResult(multiByteOutput)),
            [Agent]);

        var broker = new ToolBroker(catalog, auth) { MaxOutputBytes = 16 };
        var request = new ToolAccessRequest(Agent, Tool, Principal, Tenant, TaskId);
        using var args = JsonDocument.Parse("{}");

        var ex = await Assert.ThrowsAsync<ToolValidationException>(async () =>
            await broker.InvokeAsync(request, args.RootElement));
        Assert.Contains(Encoding.UTF8.GetByteCount(raw).ToString(), ex.Message, StringComparison.Ordinal);
    }

    private static ToolBroker CreateBroker(string schema)
    {
        var auth = new ToolAuthorizationService(new AllowAllPolicy());
        var catalog = new ToolCatalog(auth);
        catalog.Register(
            new ToolRegistration(
                new ToolDescriptor(Tool, "Validated", Agent),
                schema,
                (args, _) => ValueTask.FromResult(args.Clone())),
            [Agent]);
        return new ToolBroker(catalog, auth);
    }

    private sealed class AllowAllPolicy : IToolAccessPolicy
    {
        public ValueTask<bool> IsAllowedAsync(ToolAccessRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult(true);
    }
}
