using OpenConnect.Abstractions;
using OpenConnect.Privacy.Restoration;
using OpenConnect.Privacy.Tokenization;
using Xunit;

namespace OpenConnect.Privacy.Tests;

public sealed class TokenRestorationTests
{
    private static readonly EgressContext Context = new(new(Ulid.NewUlid()), new(Ulid.NewUlid()), new(Ulid.NewUlid()), EgressDestination.Output);

    [Fact]
    public async Task RestoresTokensInFinalUserOutputWhenScopeMatches()
    {
        using var vault = new TokenVault(new byte[32]);
        var scope = new PrivacyScope(Context.Tenant, Context.Principal, Context.Session, "model");
        var token = await vault.StoreAsync("sensitive@example.com", "EMAIL", scope, TimeSpan.FromMinutes(10));

        var service = new TokenRestorationService(vault);
        var restored = await service.RestoreAsync($"Contact us at {token} anytime.", scope, new RestorationContext(RestorationTarget.FinalUserOutput));

        Assert.Equal("Contact us at sensitive@example.com anytime.", restored);
    }

    [Fact]
    public async Task RefusesRestorationAcrossMismatchedScope()
    {
        using var vault = new TokenVault(new byte[32]);
        var originalScope = new PrivacyScope(Context.Tenant, Context.Principal, Context.Session, "model");
        var foreignScope = new PrivacyScope(new TenantId(Ulid.NewUlid()), Context.Principal, Context.Session, "model");
        var token = await vault.StoreAsync("sensitive@example.com", "EMAIL", originalScope, TimeSpan.FromMinutes(10));

        var service = new TokenRestorationService(vault);
        var restored = await service.RestoreAsync($"Contact us at {token} anytime.", foreignScope, new RestorationContext(RestorationTarget.FinalUserOutput));

        // Foreign scope cannot resolve the token; placeholder remains intact
        Assert.Equal($"Contact us at {token} anytime.", restored);
    }

    [Fact]
    public async Task RestoresOnlyAllowlistedToolArgumentFields()
    {
        using var vault = new TokenVault(new byte[32]);
        var scope = new PrivacyScope(Context.Tenant, Context.Principal, Context.Session, "tool");
        var emailToken = await vault.StoreAsync("alice@example.com", "EMAIL", scope, TimeSpan.FromMinutes(10));
        var secretToken = await vault.StoreAsync("super_secret_key", "SECRET", scope, TimeSpan.FromMinutes(10));

        var jsonArgs = $"{{\"recipient\":\"{emailToken}\",\"apiKey\":\"{secretToken}\"}}";

        var service = new TokenRestorationService(vault);
        var context = new RestorationContext(RestorationTarget.ToolArguments, new HashSet<string> { "recipient" });

        var restored = await service.RestoreAsync(jsonArgs, scope, context);

        Assert.Contains("alice@example.com", restored);
        // apiKey is NOT in allowlisted fields, must NOT be restored!
        Assert.Contains(secretToken, restored);
        Assert.DoesNotContain("super_secret_key", restored);
    }

    [Fact]
    public async Task NeverRestoresTokensInDiagnosticsTarget()
    {
        using var vault = new TokenVault(new byte[32]);
        var scope = new PrivacyScope(Context.Tenant, Context.Principal, Context.Session, "diag");
        var token = await vault.StoreAsync("alice@example.com", "EMAIL", scope, TimeSpan.FromMinutes(10));

        var service = new TokenRestorationService(vault);
        var restored = await service.RestoreAsync($"Audit log: {token}", scope, new RestorationContext(RestorationTarget.Diagnostics));

        Assert.Equal($"Audit log: {token}", restored);
    }

    [Fact]
    public async Task RestoresNestedObjectAndArrayIndexPathsWithoutRestoringUnlistedSiblings()
    {
        using var vault = new TokenVault(new byte[32]);
        var scope = new PrivacyScope(Context.Tenant, Context.Principal, Context.Session, "tool");
        var allowedEmail = await vault.StoreAsync("alice@example.com", "EMAIL", scope, TimeSpan.FromMinutes(10));
        var siblingEmail = await vault.StoreAsync("bob@example.com", "EMAIL", scope, TimeSpan.FromMinutes(10));
        var item0Phone = await vault.StoreAsync("+1-555-0100", "PHONE", scope, TimeSpan.FromMinutes(10));
        var item1Phone = await vault.StoreAsync("+1-555-0199", "PHONE", scope, TimeSpan.FromMinutes(10));
        var nestedArrayEmail = await vault.StoreAsync("carol@example.com", "EMAIL", scope, TimeSpan.FromMinutes(10));
        var secretToken = await vault.StoreAsync("sk-testsecret1234567890abcdef", "SECRET", scope, TimeSpan.FromMinutes(10));

        var jsonArgs = $$"""
        {
          "recipient": {
            "email": "{{allowedEmail}}",
            "notes": "{{siblingEmail}}",
            "secret": "{{secretToken}}"
          },
          "items": ["{{item0Phone}}", "{{item1Phone}}"],
          "recipients": [
            { "email": "{{nestedArrayEmail}}", "cc": "{{siblingEmail}}" }
          ],
          "count": 42,
          "active": true,
          "empty": null,
          "unlistedContainer": { "inner": "{{siblingEmail}}" }
        }
        """;

        var service = new TokenRestorationService(vault);
        var context = new RestorationContext(
            RestorationTarget.ToolArguments,
            new HashSet<string>(StringComparer.Ordinal)
            {
                "recipient.email",
                "recipient.secret",
                "$.items[0]",
                "recipients[0].email",
                "count",
                "active",
                "empty",
                "unlistedContainer"
            });

        var restored = await service.RestoreAsync(jsonArgs, scope, context);
        var parsed = System.Text.Json.Nodes.JsonNode.Parse(restored)!.AsObject();

        Assert.Equal("alice@example.com", parsed["recipient"]!["email"]!.GetValue<string>());
        Assert.Equal("+1-555-0100", parsed["items"]![0]!.GetValue<string>());
        Assert.Equal("carol@example.com", parsed["recipients"]![0]!["email"]!.GetValue<string>());
        // Unlisted siblings, unlisted array indices, and children of non-leaf container paths stay unrestored.
        Assert.Equal(siblingEmail, parsed["recipient"]!["notes"]!.GetValue<string>());
        Assert.Equal(item1Phone, parsed["items"]![1]!.GetValue<string>());
        Assert.Equal(siblingEmail, parsed["recipients"]![0]!["cc"]!.GetValue<string>());
        Assert.Equal(siblingEmail, parsed["unlistedContainer"]!["inner"]!.GetValue<string>());
        Assert.DoesNotContain("bob@example.com", restored);
        Assert.DoesNotContain("+1-555-0199", restored);
        // Secret-category token is never restored even when its path is allowlisted (#173 invariant).
        Assert.Equal(secretToken, parsed["recipient"]!["secret"]!.GetValue<string>());
        Assert.DoesNotContain("sk-testsecret1234567890abcdef", restored);
        // Non-string values remain intact.
        Assert.Equal(42, parsed["count"]!.GetValue<int>());
        Assert.True(parsed["active"]!.GetValue<bool>());
        Assert.Null(parsed["empty"]);
    }

    [Theory]
    [InlineData("{invalid json")]
    [InlineData("[\"{TOKEN}\"]")]
    [InlineData("\"{TOKEN}\"")]
    [InlineData("42")]
    [InlineData("null")]
    public async Task MalformedJsonAndNonObjectRootsRemainUnchangedWithoutRestoringTokens(string template)
    {
        using var vault = new TokenVault(new byte[32]);
        var scope = new PrivacyScope(Context.Tenant, Context.Principal, Context.Session, "tool");
        var emailToken = await vault.StoreAsync("alice@example.com", "EMAIL", scope, TimeSpan.FromMinutes(10));
        var payload = template.Replace("{TOKEN}", emailToken, StringComparison.Ordinal);

        var service = new TokenRestorationService(vault);
        var context = new RestorationContext(
            RestorationTarget.ToolArguments,
            new HashSet<string>(StringComparer.Ordinal) { "email", "[0]", "$.[0]" });

        var result = await service.RestoreAsync(payload, scope, context);

        Assert.Equal(payload, result);
        Assert.DoesNotContain("alice@example.com", result);
    }
}
