using Microsoft.Extensions.Logging.Abstractions;
using OpenConnect.Docs.Cloud;
using Xunit;

namespace OpenConnect.Docs.Tests;

public sealed class CloudLocalBootstrapCoordinatorTests
{
    private const string OldPassword = "Old-Bootstrap-Passphrase!";
    private const string NewPassword = "New-Bootstrap-Passphrase!";
    private const string Issuer = "local:app.example.com";

    [Fact]
    public async Task FirstRunCreatesExactlyOneAccountTenantAndOwnerMembership()
    {
        var store = new FakeStore();
        var coordinator = Create(store, Options());

        var outcome = await coordinator.ReconcileAsync(CancellationToken.None);

        var plan = Assert.IsType<CloudLocalBootstrapPlan>(store.Applied);
        Assert.True(plan.CreateAccount);
        Assert.True(plan.CreateTenant);
        Assert.True(plan.CreateMembership);
        Assert.False(plan.UpdateMembership);
        Assert.Equal(1, plan.MembershipRevision);
        Assert.Equal(CloudLocalTenantId.Compute(Issuer), plan.TenantId);
        Assert.Equal(CloudLocalEmail.ToSubjectId(plan.AccountId), plan.SubjectId);
        Assert.Equal(Issuer, plan.SubjectIssuer);
        Assert.Equal("admin@example.com", plan.EmailNormalized);
        Assert.Equal("Example Org", plan.OrganizationName);
        Assert.Equal("H|" + OldPassword, plan.PasswordHash);
        Assert.True(plan.RotateSecurityStamp);
        Assert.Equal(64, plan.SecurityStamp.Length);
        Assert.Contains("local_admin.provisioned", plan.Audits);
        Assert.Contains("tenant.created", plan.Audits);
        Assert.NotNull(outcome);
        Assert.True(outcome!.Applied);
        Assert.Equal(1, store.ApplyCalls);
    }

    [Fact]
    public async Task SecondRunWithUnchangedConfigurationIsANoOp()
    {
        var account = Existing(passwordHash: "H|" + OldPassword);
        var store = new FakeStore
        {
            State = new CloudLocalBootstrapState(account, TenantExists: true),
            Membership = new CloudLocalMembershipSnapshot("Owner", 1, 1),
        };
        var hasher = new FakeHasher { Rehash = false };
        var coordinator = new CloudLocalBootstrapCoordinator(store, hasher, Options(),
            NullLogger<CloudLocalBootstrapCoordinator>.Instance);

        var outcome = await coordinator.ReconcileAsync(CancellationToken.None);

        var plan = Assert.IsType<CloudLocalBootstrapPlan>(store.Applied);
        Assert.False(plan.CreateAccount);
        Assert.False(plan.CreateTenant);
        Assert.False(plan.CreateMembership);
        Assert.False(plan.UpdateMembership);
        Assert.False(plan.RotateSecurityStamp);
        Assert.Equal(0, hasher.HashCalls);
        Assert.Null(plan.PasswordHash);
        Assert.Equal(account.SecurityStamp, plan.SecurityStamp);
        Assert.Empty(plan.Audits);
        Assert.DoesNotContain("local_admin.hash_upgraded", plan.Audits);
        Assert.NotNull(outcome);
        Assert.False(outcome!.Applied);
        Assert.Equal(1, store.ApplyCalls);
    }

    [Fact]
    public async Task PasswordChangeRehashesAndRotatesTheSecurityStamp()
    {
        var account = Existing(passwordHash: "H|" + OldPassword, failed: 4, lockoutUntil: DateTimeOffset.UtcNow.AddMinutes(1));
        var store = new FakeStore
        {
            State = new CloudLocalBootstrapState(account, TenantExists: true),
            Membership = new CloudLocalMembershipSnapshot("Owner", 1, 1),
        };
        var coordinator = Create(store, Options(password: NewPassword));

        await coordinator.ReconcileAsync(CancellationToken.None);

        var plan = Assert.IsType<CloudLocalBootstrapPlan>(store.Applied);
        Assert.Equal("H|" + NewPassword, plan.PasswordHash);
        Assert.True(plan.RotateSecurityStamp);
        Assert.NotEqual(account.SecurityStamp, plan.SecurityStamp);
        Assert.True(plan.ClearLockout);
        Assert.Contains("credentials_updated", plan.Audits);
    }

    [Fact]
    public async Task HashUpgradeRehashesWithoutRotatingTheSecurityStamp()
    {
        var account = Existing(passwordHash: "H|" + OldPassword);
        var store = new FakeStore
        {
            State = new CloudLocalBootstrapState(account, TenantExists: true),
            Membership = new CloudLocalMembershipSnapshot("Owner", 1, 1),
        };
        var hasher = new FakeHasher { Rehash = true };
        var coordinator = new CloudLocalBootstrapCoordinator(store, hasher, Options(),
            NullLogger<CloudLocalBootstrapCoordinator>.Instance);

        var outcome = await coordinator.ReconcileAsync(CancellationToken.None);

        var plan = Assert.IsType<CloudLocalBootstrapPlan>(store.Applied);
        Assert.Equal(1, hasher.HashCalls);
        Assert.Equal("H|" + OldPassword, plan.PasswordHash);
        Assert.False(plan.RotateSecurityStamp);
        Assert.False(plan.ClearLockout);
        Assert.Equal(account.SecurityStamp, plan.SecurityStamp);
        Assert.Contains("local_admin.hash_upgraded", plan.Audits);
        Assert.DoesNotContain("credentials_updated", plan.Audits);
        Assert.True(outcome!.Applied);
    }

    [Fact]
    public async Task EmailChangeKeepsTheSameSubjectIdentity()
    {
        var account = Existing(passwordHash: "H|" + OldPassword, email: "old@example.com");
        var store = new FakeStore
        {
            State = new CloudLocalBootstrapState(account, TenantExists: true),
            Membership = new CloudLocalMembershipSnapshot("Owner", 1, 1),
        };
        var coordinator = Create(store, Options(email: "new@example.com"));

        await coordinator.ReconcileAsync(CancellationToken.None);

        var plan = Assert.IsType<CloudLocalBootstrapPlan>(store.Applied);
        Assert.Equal(account.Id, plan.AccountId);
        Assert.Equal(CloudLocalEmail.ToSubjectId(account.Id), plan.SubjectId);
        Assert.Equal("new@example.com", plan.EmailNormalized);
        Assert.True(plan.RotateSecurityStamp);
        Assert.Contains("email_updated", plan.Audits);
        Assert.DoesNotContain("credentials_updated", plan.Audits);
    }

    [Fact]
    public async Task ACollisionFromTheStoreFailsClosedAndAppliesNothing()
    {
        var store = new FakeStore
        {
            LoadException = new CloudLocalIdentityConfigurationException(CloudLocalIdentityCodes.BootstrapAmbiguous),
        };
        var coordinator = Create(store, Options());

        var exception = await Assert.ThrowsAsync<CloudLocalIdentityConfigurationException>(
            () => coordinator.ReconcileAsync(CancellationToken.None));

        Assert.Equal(CloudLocalIdentityCodes.BootstrapAmbiguous, exception.Code);
        Assert.Equal(0, store.ApplyCalls);
        Assert.Null(store.Applied);
    }

    [Fact]
    public async Task MembershipRevisionIsAtLeastOneAndTracksTheLastRevision()
    {
        var store = new FakeStore
        {
            State = new CloudLocalBootstrapState(Existing(passwordHash: "H|" + OldPassword), TenantExists: true),
            Membership = new CloudLocalMembershipSnapshot("Owner", 0, 0),
        };
        await Create(store, Options()).ReconcileAsync(CancellationToken.None);
        Assert.Equal(1, store.Applied!.MembershipRevision);

        var highStore = new FakeStore
        {
            State = new CloudLocalBootstrapState(Existing(passwordHash: "H|" + OldPassword), TenantExists: true),
            Membership = new CloudLocalMembershipSnapshot("Owner", 7, 7),
        };
        await Create(highStore, Options()).ReconcileAsync(CancellationToken.None);
        Assert.Equal(7, highStore.Applied!.MembershipRevision);
        Assert.False(highStore.Applied.UpdateMembership);
    }

    [Fact]
    public async Task ANonOwnerMembershipIsReconciledBackToOwner()
    {
        var store = new FakeStore
        {
            State = new CloudLocalBootstrapState(Existing(passwordHash: "H|" + OldPassword), TenantExists: true),
            Membership = new CloudLocalMembershipSnapshot("Developer", 3, 3),
        };

        await Create(store, Options()).ReconcileAsync(CancellationToken.None);

        Assert.True(store.Applied!.UpdateMembership);
    }

    [Fact]
    public async Task DisabledBootstrapDoesNothing()
    {
        var store = new FakeStore();
        var options = new CloudLocalIdentityOptions { Enabled = true, BootstrapEnabled = false, Issuer = Issuer };
        var coordinator = new CloudLocalBootstrapCoordinator(store, new FakeHasher(), options,
            NullLogger<CloudLocalBootstrapCoordinator>.Instance);

        Assert.Null(await coordinator.ReconcileAsync(CancellationToken.None));
        Assert.Equal(0, store.ApplyCalls);
    }

    private static CloudLocalBootstrapCoordinator Create(FakeStore store, CloudLocalIdentityOptions options) =>
        new(store, new FakeHasher(), options, NullLogger<CloudLocalBootstrapCoordinator>.Instance);

    private static CloudLocalIdentityOptions Options(string password = OldPassword,
        string email = "Admin@Example.com", string organization = "Example Org") => new()
        {
            Enabled = true,
            Issuer = Issuer,
            BootstrapEnabled = true,
            BootstrapEmail = email,
            BootstrapPassword = password,
            BootstrapOrganizationName = organization,
            SyncCredentials = true,
            SessionMinutes = 60,
        };

    private static CloudLocalAccountAuthSnapshot Existing(string passwordHash, string email = "Admin@Example.com",
        int failed = 0, DateTimeOffset? lockoutUntil = null) =>
        new(Guid.NewGuid(), CloudLocalEmail.Normalize(email), CloudLocalEmail.Display(email), passwordHash,
            "old-security-stamp", failed, lockoutUntil);

    private sealed class FakeHasher : ICloudLocalPasswordHasher
    {
        public bool Rehash { get; set; }
        public int HashCalls { get; private set; }

        public string Hash(string password)
        {
            HashCalls++;
            return "H|" + password;
        }

        public bool Verify(string passwordHash, string password) => passwordHash == "H|" + password;
        public bool NeedsRehash(string passwordHash) => Rehash;
        public void PerformDummyVerification(string password) { }
        public void Warmup() { }
    }

    private sealed class FakeStore : ICloudLocalAccountStore
    {
        public CloudLocalBootstrapState State { get; set; } = new(null, false);
        public CloudLocalMembershipSnapshot? Membership { get; set; }
        public Exception? LoadException { get; set; }
        public CloudLocalBootstrapPlan? Applied { get; private set; }
        public int ApplyCalls { get; private set; }

        public Task<CloudLocalAccountAuthSnapshot?> FindByNormalizedEmailAsync(string normalizedEmail,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<CloudLocalAccountSessionSnapshot?> FindSessionAsync(Guid accountId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<bool> RecordFailureAsync(Guid accountId, int expectedFailedCount, int failedCount,
            DateTimeOffset? lockoutUntil, DateTimeOffset now, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task ResetFailuresAsync(Guid accountId, DateTimeOffset now, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<CloudLocalBootstrapState> LoadBootstrapStateAsync(Guid tenantId, CancellationToken cancellationToken) =>
            LoadException is null
                ? Task.FromResult(State)
                : Task.FromException<CloudLocalBootstrapState>(LoadException);

        public Task<CloudLocalMembershipSnapshot?> FindMembershipAsync(Guid tenantId, string subjectIssuer,
            string subjectId, string subjectHash, CancellationToken cancellationToken) =>
            Task.FromResult(Membership);

        public Task ApplyBootstrapAsync(CloudLocalBootstrapPlan plan, CancellationToken cancellationToken)
        {
            ApplyCalls++;
            Applied = plan;
            return Task.CompletedTask;
        }
    }
    [Fact]
    public async Task MembershipRevisionNeverLowersBelowTheObservedRevision()
    {
        var store = new FakeStore
        {
            State = new CloudLocalBootstrapState(Existing(passwordHash: "H|" + OldPassword), TenantExists: true),
            Membership = new CloudLocalMembershipSnapshot("Owner", 7, 3),
        };

        await Create(store, Options()).ReconcileAsync(CancellationToken.None);

        var plan = Assert.IsType<CloudLocalBootstrapPlan>(store.Applied);
        Assert.True(plan.MembershipRevision >= 7,
            $"Revision {plan.MembershipRevision} must not downgrade the observed revision 7.");
        Assert.Equal(7, plan.MembershipRevision);
        Assert.False(plan.UpdateMembership);
    }
}
