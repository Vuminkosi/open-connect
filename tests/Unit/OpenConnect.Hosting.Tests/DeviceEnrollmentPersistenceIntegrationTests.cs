#if NET10_0
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Core.Messaging;
using OpenConnect.Persistence.EFCore.Context;
using OpenConnect.Persistence.EFCore.Messaging;
using Xunit;

namespace OpenConnect.Hosting.Tests;

public sealed class DeviceEnrollmentPersistenceIntegrationTests
{
    [Fact]
    public async Task RevocationDuringInitialTokenGenerationPreventsTokenDelivery()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseSqlite(connection).Options;
        await using var db = new OpenConnectDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var store = new EfDeviceEnrollmentStore<OpenConnectDbContext>(db);
        var issuer = new CountingTokenIssuer { BlockIssue = true };
        var coordinator = new DeviceEnrollmentCoordinator(store, new AllowEnrollment(), issuer, new MessagingCryptoEnvelopeService());
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var device = new DeviceId(Ulid.NewUlid());
        var (publicKey, privateKey) = MessagingCryptoEnvelopeService.GenerateDeviceKeyPair();
        var created = await coordinator.InitiateEnrollmentAsync(tenant, "crm", principal, "https://issuer.example", "subject",
            new Uri("https://gateway.example/"));
        var claim = DeviceEnrollmentCoordinator.BuildClaimChallengeBytes(created.Record.EnrollmentId, created.Record.TokenHashSha256, device);
        var claimed = await coordinator.ClaimEnrollmentAsync(created.PlaintextEnrollmentToken, device, publicKey, "phone", DevicePlatform.Android,
            MessagingCryptoEnvelopeService.SignProofOfPossession(privateKey, claim));
        await coordinator.ApproveEnrollmentAsync(tenant, "crm", principal, claimed.EnrollmentId);
        var proof = MessagingCryptoEnvelopeService.SignProofOfPossession(privateKey, Convert.FromBase64String(claimed.ChallengeNonceBase64!));
        var pending = coordinator.CompleteEnrollmentAsync(tenant, claimed.EnrollmentId, device, proof, "mobile").AsTask();
        try
        {
            await issuer.IssueStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await coordinator.RevokeDeviceAsync(tenant, "crm", principal, device);
        }
        finally { issuer.ResumeIssue.TrySetResult(); }
        var error = await Assert.ThrowsAsync<MessagingDomainException>(() => pending);
        Assert.Equal(ErrorCodes.DeviceRevoked, error.ErrorCode);
        Assert.Equal(DeviceStatus.Revoked, (await store.GetDeviceAsync(tenant, device))!.Status);
        Assert.Empty(await db.MessagingRefreshGrants.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task RevokedDeviceCannotBeReenrolledOrReceiveAnotherToken()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseSqlite(connection).Options;
        await using var db = new OpenConnectDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var store = new EfDeviceEnrollmentStore<OpenConnectDbContext>(db);
        var issuer = new CountingTokenIssuer();
        var coordinator = new DeviceEnrollmentCoordinator(store, new AllowEnrollment(), issuer, new MessagingCryptoEnvelopeService());
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var deviceId = new DeviceId(Ulid.NewUlid());
        var (publicKey, privateKey) = MessagingCryptoEnvelopeService.GenerateDeviceKeyPair();

        async Task<(EnrollmentId Id, byte[] Signature)> PairAsync()
        {
            var created = await coordinator.InitiateEnrollmentAsync(tenant, "crm", principal, "https://issuer.example", "subject",
                new Uri("https://gateway.example/"));
            var challenge = DeviceEnrollmentCoordinator.BuildClaimChallengeBytes(created.Record.EnrollmentId, created.Record.TokenHashSha256, deviceId);
            var claimSignature = MessagingCryptoEnvelopeService.SignProofOfPossession(privateKey, challenge);
            var claimed = await coordinator.ClaimEnrollmentAsync(created.PlaintextEnrollmentToken, deviceId, publicKey, "phone", DevicePlatform.Android, claimSignature);
            await coordinator.ApproveEnrollmentAsync(tenant, "crm", principal, claimed.EnrollmentId);
            return (claimed.EnrollmentId, MessagingCryptoEnvelopeService.SignProofOfPossession(privateKey, Convert.FromBase64String(claimed.ChallengeNonceBase64!)));
        }

        var first = await PairAsync();
        var initial = await coordinator.CompleteEnrollmentAsync(tenant, first.Id, deviceId, first.Signature, "mobile");
        Assert.Equal(1, issuer.Issued);
        var pendingRotation = coordinator.RotateRefreshTokenAsync(initial.RefreshToken, deviceId).AsTask();
        try
        {
            await issuer.RotationStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await store.RevokeRefreshFamilyAsync(tenant, initial.FamilyId, DateTimeOffset.UtcNow);
        }
        finally { issuer.ResumeRotation.TrySetResult(); }
        var rotationError = await Assert.ThrowsAsync<MessagingDomainException>(() => pendingRotation);
        Assert.Equal(ErrorCodes.TokenReuseDetected, rotationError.ErrorCode);
        await coordinator.RevokeDeviceAsync(tenant, "crm", principal, deviceId);
        var second = await PairAsync();
        var error = await Assert.ThrowsAsync<MessagingDomainException>(() =>
            coordinator.CompleteEnrollmentAsync(tenant, second.Id, deviceId, second.Signature, "mobile").AsTask());
        Assert.Equal(ErrorCodes.Conflict, error.ErrorCode);
        Assert.Equal(1, issuer.Issued);
        var current = await store.GetDeviceAsync(tenant, deviceId);
        Assert.NotNull(current);
        Assert.Equal(DeviceStatus.Revoked, current.Status);
    }

    private sealed class AllowEnrollment : IDeviceEnrollmentAuthorizer
    {
        public ValueTask<MessagingAuthorizationDecision> AuthorizeInitiateAsync(TenantId t, string a, PrincipalId p, CancellationToken c = default) => ValueTask.FromResult(new MessagingAuthorizationDecision(true));
        public ValueTask<MessagingAuthorizationDecision> AuthorizeConfirmAsync(TenantId t, string a, PrincipalId p, EnrollmentId e, CancellationToken c = default) => ValueTask.FromResult(new MessagingAuthorizationDecision(true));
        public ValueTask<MessagingAuthorizationDecision> AuthorizeRevokeAsync(TenantId t, string a, PrincipalId p, DeviceId d, CancellationToken c = default) => ValueTask.FromResult(new MessagingAuthorizationDecision(true));
    }

    private sealed class CountingTokenIssuer : IMobileTokenIssuer
    {
        public int Issued { get; private set; }
        public bool BlockIssue { get; init; }
        public TaskCompletionSource IssueStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ResumeIssue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource RotationStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ResumeRotation { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<MobileTokenBundle> IssueAsync(TenantId t, string a, PrincipalId p, DeviceId d, string i, string s, string audience, CancellationToken c = default)
        {
            Issued++;
            IssueStarted.TrySetResult();
            if (BlockIssue)
                await ResumeIssue.Task.WaitAsync(TimeSpan.FromSeconds(10), c);
            var now = DateTimeOffset.UtcNow;
            return new MobileTokenBundle("access", now.AddMinutes(5), "refresh", now.AddHours(1), new RefreshGrantId(Ulid.NewUlid()), "family", d);
        }
        public async ValueTask<MobileTokenBundle> RotateAsync(RefreshGrantRecord grant, CancellationToken c = default)
        {
            RotationStarted.TrySetResult();
            await ResumeRotation.Task.WaitAsync(TimeSpan.FromSeconds(10), c);
            var now = DateTimeOffset.UtcNow;
            return new MobileTokenBundle("next-access", now.AddMinutes(5), "next-refresh", now.AddHours(1),
                new RefreshGrantId(Ulid.NewUlid()), grant.FamilyId, grant.DeviceId);
        }
    }
}
#endif
