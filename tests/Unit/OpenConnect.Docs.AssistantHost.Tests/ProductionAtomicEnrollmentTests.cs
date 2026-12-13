using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Core.Messaging;
using OpenConnect.Docs.AssistantHost.Identity;
using OpenConnect.Persistence.EFCore.Context;
using OpenConnect.Persistence.EFCore.Messaging;
using Xunit;

namespace OpenConnect.Docs.AssistantHost.Tests;

public sealed class ProductionAtomicEnrollmentTests
{
    [Fact]
    public async Task IssuanceFailuresRollbackPairingAndRefreshRotation()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseSqlite(connection).Options;
        await VerifyRollbackAsync(options);
    }

    [ApplicationMigrationPostgresFact]
    public async Task PostgresIssuanceFailuresRollbackPairingAndRefreshRotation()
    {
        var adminOptions = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("OPENCONNECT_TEST_APPLICATION_POSTGRES_ADMIN")) { Pooling = false };
        var databaseName = "oc_atomic_test_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(adminOptions.ConnectionString);
        await admin.OpenAsync();
        var created = false;
        try
        {
            await using (var create = new NpgsqlCommand($"CREATE DATABASE \"{databaseName}\"", admin))
                await create.ExecuteNonQueryAsync();
            created = true;
            var databaseOptions = new NpgsqlConnectionStringBuilder(adminOptions.ConnectionString) { Database = databaseName };
            var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(databaseOptions.ConnectionString).Options;
            await VerifyRollbackAsync(options);
            await VerifyConcurrentRotationAsync(options);
        }
        finally
        {
            if (created)
            {
                await using var drop = new NpgsqlCommand($"DROP DATABASE \"{databaseName}\"", admin);
                await drop.ExecuteNonQueryAsync();
            }
        }
    }

    private static async Task VerifyConcurrentRotationAsync(DbContextOptions<OpenConnectDbContext> options)
    {
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var device = new DeviceId(Ulid.NewUlid());
        var (publicKey, privateKey) = MessagingCryptoEnvelopeService.GenerateDeviceKeyPair();
        MobileTokenBundle initial;
        await using (var setup = new OpenConnectDbContext(options))
        {
            var store = new EfDeviceEnrollmentStore<OpenConnectDbContext>(setup);
            var inner = new DeviceEnrollmentCoordinator(store, new Allow(), new TokenIssuer(), new MessagingCryptoEnvelopeService());
            var coordinator = new ProductionAtomicEnrollmentCoordinator(inner, store, setup, TimeProvider.System);
            var enrollment = await coordinator.InitiateEnrollmentAsync(tenant, "app", principal, "issuer", "subject", new Uri("https://gateway.example/"));
            var challenge = DeviceEnrollmentCoordinator.BuildClaimChallengeBytes(enrollment.Record.EnrollmentId, enrollment.Record.TokenHashSha256, device);
            var claimed = await coordinator.ClaimEnrollmentAsync(enrollment.PlaintextEnrollmentToken, device, publicKey, "phone", DevicePlatform.Android,
                MessagingCryptoEnvelopeService.SignProofOfPossession(privateKey, challenge));
            await coordinator.ApproveEnrollmentAsync(tenant, "app", principal, claimed.EnrollmentId);
            var proof = MessagingCryptoEnvelopeService.SignProofOfPossession(privateKey, Convert.FromBase64String(claimed.ChallengeNonceBase64!));
            initial = await coordinator.CompleteEnrollmentAsync(tenant, claimed.EnrollmentId, device, proof, "mobile");
        }
        var issuer = new TokenIssuer { BlockRotation = true };
        async Task<string> RotateAsync()
        {
            await using var db = new OpenConnectDbContext(options);
            var store = new EfDeviceEnrollmentStore<OpenConnectDbContext>(db);
            var inner = new DeviceEnrollmentCoordinator(store, new Allow(), issuer, new MessagingCryptoEnvelopeService());
            var coordinator = new ProductionAtomicEnrollmentCoordinator(inner, store, db, TimeProvider.System);
            try
            { await coordinator.RotateRefreshTokenAsync(initial.RefreshToken, device); return "succeeded"; }
            catch (MessagingDomainException exception) { return exception.ErrorCode; }
        }
        var first = RotateAsync();
        Task<string>? second = null;
        try
        {
            await issuer.RotationStarted.Task.WaitAsync(TimeSpan.FromSeconds(45));
            second = RotateAsync();
            await using var observer = new NpgsqlConnection(options.Extensions.OfType<Microsoft.EntityFrameworkCore.Infrastructure.RelationalOptionsExtension>().Single().ConnectionString);
            await observer.OpenAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            while (true)
            {
                await using var query = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM pg_locks WHERE locktype = 'advisory' AND NOT granted)", observer);
                if ((bool)(await query.ExecuteScalarAsync(timeout.Token))!)
                    break;
                await Task.Delay(100, timeout.Token);
            }
        }
        finally { issuer.ResumeRotation.TrySetResult(); }
        Assert.NotNull(second);
        var outcomes = await Task.WhenAll(first, second!).WaitAsync(TimeSpan.FromMinutes(2));
        Assert.Single(outcomes, outcome => outcome == "succeeded");
        Assert.Single(outcomes, outcome => outcome == ErrorCodes.TokenReuseDetected);
        await using var verify = new OpenConnectDbContext(options);
        var tenantKey = tenant.Value.ToString();
        var grants = await verify.MessagingRefreshGrants.AsNoTracking().Where(item => item.TenantId == tenantKey).ToListAsync();
        Assert.Equal(2, grants.Count);
        Assert.All(grants, grant => Assert.Equal(nameof(RefreshGrantStatus.Revoked), grant.Status));
    }

    private static async Task VerifyRollbackAsync(DbContextOptions<OpenConnectDbContext> options)
    {
        await using var db = new OpenConnectDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var store = new EfDeviceEnrollmentStore<OpenConnectDbContext>(db);
        var issuer = new TokenIssuer { FailIssue = true };
        var inner = new DeviceEnrollmentCoordinator(store, new Allow(), issuer, new MessagingCryptoEnvelopeService());
        var coordinator = new ProductionAtomicEnrollmentCoordinator(inner, store, db, TimeProvider.System);
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var device = new DeviceId(Ulid.NewUlid());
        var (publicKey, privateKey) = MessagingCryptoEnvelopeService.GenerateDeviceKeyPair();
        var enrollment = await coordinator.InitiateEnrollmentAsync(tenant, "app", principal, "issuer", "subject", new Uri("https://gateway.example/"));
        var claim = DeviceEnrollmentCoordinator.BuildClaimChallengeBytes(enrollment.Record.EnrollmentId, enrollment.Record.TokenHashSha256, device);
        var claimed = await coordinator.ClaimEnrollmentAsync(enrollment.PlaintextEnrollmentToken, device, publicKey, "phone", DevicePlatform.Android,
            MessagingCryptoEnvelopeService.SignProofOfPossession(privateKey, claim));
        await coordinator.ApproveEnrollmentAsync(tenant, "app", principal, claimed.EnrollmentId);
        var proof = MessagingCryptoEnvelopeService.SignProofOfPossession(privateKey, Convert.FromBase64String(claimed.ChallengeNonceBase64!));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await coordinator.CompleteEnrollmentAsync(tenant, claimed.EnrollmentId, device, proof, "mobile"));
        Assert.Equal(EnrollmentState.Approved, (await store.GetEnrollmentAsync(tenant, claimed.EnrollmentId))!.State);
        Assert.Null(await store.GetDeviceAsync(tenant, device));
        Assert.Empty(await db.MessagingRefreshGrants.AsNoTracking().ToListAsync());
        issuer.FailIssue = false;
        var tokens = await coordinator.CompleteEnrollmentAsync(tenant, claimed.EnrollmentId, device, proof, "mobile");
        Assert.Equal(EnrollmentState.Consumed, (await store.GetEnrollmentAsync(tenant, claimed.EnrollmentId))!.State);
        issuer.FailRotation = true;
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await coordinator.RotateRefreshTokenAsync(tokens.RefreshToken, device));
        var hash = DeviceEnrollmentCoordinator.ComputeTokenHashSha256(tokens.RefreshToken);
        Assert.Equal(RefreshGrantStatus.Active, (await store.GetRefreshGrantByTokenHashAsync(hash))!.Status);
        Assert.Single(await db.MessagingRefreshGrants.AsNoTracking().ToListAsync());
        issuer.FailRotation = false;
        var rotated = await coordinator.RotateRefreshTokenAsync(tokens.RefreshToken, device);
        var reuse = await Assert.ThrowsAsync<MessagingDomainException>(async () => await coordinator.RotateRefreshTokenAsync(tokens.RefreshToken, device));
        Assert.Equal(ErrorCodes.TokenReuseDetected, reuse.ErrorCode);
        var rotatedHash = DeviceEnrollmentCoordinator.ComputeTokenHashSha256(rotated.RefreshToken);
        Assert.Equal(RefreshGrantStatus.Revoked, (await store.GetRefreshGrantByTokenHashAsync(rotatedHash))!.Status);
    }

    private sealed class Allow : IDeviceEnrollmentAuthorizer
    {
        public ValueTask<MessagingAuthorizationDecision> AuthorizeInitiateAsync(TenantId t, string a, PrincipalId p, CancellationToken c = default) => ValueTask.FromResult(new MessagingAuthorizationDecision(true));
        public ValueTask<MessagingAuthorizationDecision> AuthorizeConfirmAsync(TenantId t, string a, PrincipalId p, EnrollmentId e, CancellationToken c = default) => ValueTask.FromResult(new MessagingAuthorizationDecision(true));
        public ValueTask<MessagingAuthorizationDecision> AuthorizeRevokeAsync(TenantId t, string a, PrincipalId p, DeviceId d, CancellationToken c = default) => ValueTask.FromResult(new MessagingAuthorizationDecision(true));
    }

    private sealed class TokenIssuer : IMobileTokenIssuer
    {
        private readonly string _refresh = "refresh-" + Guid.NewGuid().ToString("N");
        private readonly string _family = "family-" + Guid.NewGuid().ToString("N");
        public bool FailIssue { get; set; }
        public bool FailRotation { get; set; }
        public bool BlockRotation { get; set; }
        public TaskCompletionSource RotationStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ResumeRotation { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ValueTask<MobileTokenBundle> IssueAsync(TenantId t, string a, PrincipalId p, DeviceId d, string i, string s, string audience, CancellationToken c = default)
        {
            if (FailIssue)
                throw new InvalidOperationException("issuer unavailable");
            var now = DateTimeOffset.UtcNow;
            return ValueTask.FromResult(new MobileTokenBundle("access", now.AddMinutes(5), _refresh, now.AddHours(1), new RefreshGrantId(Ulid.NewUlid()), _family, d));
        }
        public async ValueTask<MobileTokenBundle> RotateAsync(RefreshGrantRecord grant, CancellationToken c = default)
        {
            if (FailRotation)
                throw new InvalidOperationException("issuer unavailable");
            if (BlockRotation)
            {
                RotationStarted.TrySetResult();
                await ResumeRotation.Task.WaitAsync(c);
            }
            var now = DateTimeOffset.UtcNow;
            return new MobileTokenBundle("next-access", now.AddMinutes(5), "next-" + _refresh, grant.ExpiresAt,
                new RefreshGrantId(Ulid.NewUlid()), grant.FamilyId, grant.DeviceId);
        }
    }
}
