using System.Collections.Concurrent;
using System.Security.Cryptography;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Persistence;
using OpenConnect.Privacy.Tokenization;
using Xunit;

namespace OpenConnect.Privacy.Tests;

public sealed class DurableTokenVaultTests
{
    [Fact]
    public async Task DurableTokenVault_survives_restart_supports_key_rotation_enforces_scope_and_purges_expired()
    {
        var backingStore = new InMemoryPersistentTokenStore();
        var keyV1 = RandomNumberGenerator.GetBytes(32);
        var keyV2 = RandomNumberGenerator.GetBytes(32);
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));

        var tenantA = new TenantId(Ulid.NewUlid());
        var tenantB = new TenantId(Ulid.NewUlid());
        var principal1 = new PrincipalId(Ulid.NewUlid());
        var session1 = new SessionId(Ulid.NewUlid());
        var scopeA = new PrivacyScope(tenantA, principal1, session1, "egress-masking");
        var scopeOtherTenant = new PrivacyScope(tenantB, principal1, session1, "egress-masking");

        string tokenV1;
        // Instance 1: store token under key v1
        using (var vault1 = new DurableTokenVault(backingStore, new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["v1"] = keyV1 }, "v1", clock))
        {
            tokenV1 = await vault1.StoreAsync("alice@example.org", "EMAIL", scopeA, TimeSpan.FromMinutes(10));
            Assert.StartsWith("[OC_", tokenV1, StringComparison.Ordinal);
        }

        // Instance 2 (simulated host restart + key rotation to v2): old v1 token resolves, new v2 token stores & resolves
        string tokenV2;
        using (var vault2 = new DurableTokenVault(
            backingStore,
            new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["v1"] = keyV1, ["v2"] = keyV2 },
            activeKeyVersion: "v2",
            timeProvider: clock))
        {
            Assert.Equal("alice@example.org", await vault2.ResolveAsync(tokenV1, scopeA));
            Assert.Null(await vault2.ResolveAsync(tokenV1, scopeOtherTenant));

            tokenV2 = await vault2.StoreAsync("555-0199", "PHONE", scopeA, TimeSpan.FromMinutes(10));
            Assert.Equal("555-0199", await vault2.ResolveAsync(tokenV2, scopeA));
        }

        // Tampering ciphertext fails closed (returns null)
        backingStore.Tamper(tokenV1);
        using (var vaultTamper = new DurableTokenVault(backingStore, new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["v1"] = keyV1 }, "v1", clock))
        {
            Assert.Null(await vaultTamper.ResolveAsync(tokenV1, scopeA));
        }

        // Advance past expiry -> tokens fail closed and purge cleanly
        clock.Advance(TimeSpan.FromMinutes(11));
        using (var vault3 = new DurableTokenVault(
            backingStore,
            new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["v1"] = keyV1, ["v2"] = keyV2 },
            activeKeyVersion: "v2",
            timeProvider: clock))
        {
            Assert.Null(await vault3.ResolveAsync(tokenV2, scopeA));
            await vault3.PurgeExpiredAsync();
            Assert.Equal(0, backingStore.Count);
        }
    }

    private sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class InMemoryPersistentTokenStore : IPrivacyTokenVault
    {
        private readonly ConcurrentDictionary<(string TokenId, TenantId TenantId, string Scope, SessionId SessionId), PrivacyTokenBinding> _rows = new();

        public int Count => _rows.Count;

        public Task StoreAsync(PrivacyTokenBinding binding, CancellationToken ct = default)
        {
            _rows[(binding.TokenId, binding.TenantId, binding.PrincipalOrWorkloadScope, binding.SessionId)] = binding;
            return Task.CompletedTask;
        }

        public Task<PrivacyTokenBinding?> GetAsync(string tokenId, TenantId tenantId, string principalOrWorkloadScope, SessionId sessionId, CancellationToken ct = default)
        {
            _rows.TryGetValue((tokenId, tenantId, principalOrWorkloadScope, sessionId), out var binding);
            return Task.FromResult(binding);
        }

        public Task DeleteExpiredAsync(DateTimeOffset nowUtc, CancellationToken ct = default)
        {
            foreach (var kv in _rows)
            {
                if (kv.Value.ExpiresAt <= nowUtc)
                    _rows.TryRemove(kv.Key, out _);
            }
            return Task.CompletedTask;
        }

        public void Tamper(string tokenId)
        {
            foreach (var kv in _rows)
            {
                if (kv.Key.TokenId == tokenId)
                {
                    var mutated = kv.Value.EncryptedValue.ToArray();
                    mutated[^1] ^= 0xFF;
                    _rows[kv.Key] = kv.Value with { EncryptedValue = mutated };
                }
            }
        }
    }
}
