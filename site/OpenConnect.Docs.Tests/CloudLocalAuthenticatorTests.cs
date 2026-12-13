using OpenConnect.Docs.Cloud;
using Xunit;

namespace OpenConnect.Docs.Tests;

public sealed class CloudLocalAuthenticatorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task UnknownEmailTakesTheDummyPathAndReturnsTheSameGenericResult()
    {
        var store = new FakeStore();
        var hasher = new FakeHasher { VerifyResult = false };
        var authenticator = new CloudLocalAuthenticator(store, hasher, new ManualClock(Now));

        var result = await authenticator.AuthenticateAsync("missing@example.com", "anything", CancellationToken.None);

        Assert.Equal(CloudLocalAuthenticationResult.Invalid, result);
        Assert.Null(result.Account);
        Assert.Equal(1, hasher.DummyVerifications);
        Assert.Empty(store.Accounts);
    }

    [Fact]
    public async Task FailedAttemptForAKnownAccountIncrementsTheCounter()
    {
        var account = Account(failed: 0);
        var store = new FakeStore(account);
        var authenticator = new CloudLocalAuthenticator(store, new FakeHasher { VerifyResult = false }, new ManualClock(Now));

        var result = await authenticator.AuthenticateAsync(account.EmailNormalized, "wrong", CancellationToken.None);

        Assert.Equal(CloudLocalAuthenticationResult.Invalid, result);
        Assert.Equal(1, store.Get(account.Id).FailedCount);
        Assert.Null(store.Get(account.Id).LockoutUntil);
        Assert.Equal(0, store.ResetCalls);
    }

    [Fact]
    public async Task FiveFailuresLockForFiveMinutesAndTenFailuresLockForFifteenMinutes()
    {
        var account = Account(failed: CloudLocalLockoutPolicy.FirstThreshold - 1);
        var store = new FakeStore(account);
        var authenticator = new CloudLocalAuthenticator(store, new FakeHasher { VerifyResult = false }, new ManualClock(Now));

        await authenticator.AuthenticateAsync(account.EmailNormalized, "wrong", CancellationToken.None);

        var first = store.Get(account.Id);
        Assert.Equal(CloudLocalLockoutPolicy.FirstThreshold, first.FailedCount);
        Assert.Equal(Now.Add(CloudLocalLockoutPolicy.FirstLockout), first.LockoutUntil);

        var escalated = Account(failed: CloudLocalLockoutPolicy.EscalatedThreshold - 1);
        var escalatedStore = new FakeStore(escalated);
        var escalatedAuthenticator = new CloudLocalAuthenticator(escalatedStore,
            new FakeHasher { VerifyResult = false }, new ManualClock(Now));

        await escalatedAuthenticator.AuthenticateAsync(escalated.EmailNormalized, "wrong", CancellationToken.None);

        var second = escalatedStore.Get(escalated.Id);
        Assert.Equal(CloudLocalLockoutPolicy.EscalatedThreshold, second.FailedCount);
        Assert.Equal(Now.Add(CloudLocalLockoutPolicy.MaximumLockout), second.LockoutUntil);

        var capped = Account(failed: CloudLocalLockoutPolicy.EscalatedThreshold + 10);
        var cappedStore = new FakeStore(capped);
        var cappedAuthenticator = new CloudLocalAuthenticator(cappedStore,
            new FakeHasher { VerifyResult = false }, new ManualClock(Now));

        await cappedAuthenticator.AuthenticateAsync(capped.EmailNormalized, "wrong", CancellationToken.None);

        var third = cappedStore.Get(capped.Id);
        Assert.Equal(CloudLocalLockoutPolicy.EscalatedThreshold + 11, third.FailedCount);
        Assert.Equal(Now.Add(CloudLocalLockoutPolicy.MaximumLockout), third.LockoutUntil);
    }

    [Fact]
    public async Task ACorrectPasswordDuringLockoutIsStillRejectedWithTheGenericLockoutResult()
    {
        var account = Account(failed: 5, lockoutUntil: Now.AddMinutes(1));
        var store = new FakeStore(account);
        var authenticator = new CloudLocalAuthenticator(store, new FakeHasher { VerifyResult = true }, new ManualClock(Now));

        var result = await authenticator.AuthenticateAsync(account.EmailNormalized, "correct", CancellationToken.None);

        Assert.Equal(CloudLocalAuthenticationResult.LockedOut, result);
        Assert.Null(result.Account);
        Assert.Equal(5, store.Get(account.Id).FailedCount);
    }

    [Fact]
    public async Task SuccessClearsTheFailureCounterAndLockout()
    {
        var account = Account(failed: 3, lockoutUntil: null);
        var store = new FakeStore(account);
        var authenticator = new CloudLocalAuthenticator(store, new FakeHasher { VerifyResult = true }, new ManualClock(Now));

        var result = await authenticator.AuthenticateAsync(account.EmailNormalized, "correct", CancellationToken.None);

        Assert.Equal(CloudLocalAuthenticationStatus.Succeeded, result.Status);
        Assert.Equal(account.Id, result.Account?.Id);
        Assert.Equal(0, store.Get(account.Id).FailedCount);
        Assert.Null(store.Get(account.Id).LockoutUntil);
        Assert.Equal(1, store.ResetCalls);
    }

    [Fact]
    public async Task ConcurrentFailedAttemptsAreNotLost()
    {
        var account = Account(failed: 0);
        var store = new FakeStore(account);
        var authenticator = new CloudLocalAuthenticator(store, new FakeHasher { VerifyResult = false }, new ManualClock(Now));

        await Task.WhenAll(
            authenticator.AuthenticateAsync(account.EmailNormalized, "wrong", CancellationToken.None),
            authenticator.AuthenticateAsync(account.EmailNormalized, "wrong", CancellationToken.None));

        Assert.Equal(2, store.Get(account.Id).FailedCount);
        Assert.True(store.RecordAttempts >= 2);
    }

    private static CloudLocalAccountAuthSnapshot Account(int failed, DateTimeOffset? lockoutUntil = null,
        string email = "User@Example.com")
    {
        return new CloudLocalAccountAuthSnapshot(Guid.NewGuid(), CloudLocalEmail.Normalize(email),
            CloudLocalEmail.Display(email), "hash", "stamp", failed, lockoutUntil);
    }

    private sealed class FakeHasher : ICloudLocalPasswordHasher
    {
        public bool VerifyResult { get; set; }
        public int DummyVerifications { get; private set; }

        public string Hash(string password) => "hash:" + password;
        public bool Verify(string passwordHash, string password) => VerifyResult;

        public void PerformDummyVerification(string password) => DummyVerifications++;

        public void Warmup() { }
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FakeStore : ICloudLocalAccountStore
    {
        private readonly object _gate = new();
        private readonly Dictionary<Guid, CloudLocalAccountAuthSnapshot> _accounts = [];

        public FakeStore(params CloudLocalAccountAuthSnapshot[] accounts)
        {
            foreach (var account in accounts)
                _accounts[account.Id] = account;
        }

        public IReadOnlyCollection<CloudLocalAccountAuthSnapshot> Accounts
        {
            get { lock (_gate) return _accounts.Values.ToArray(); }
        }

        public int RecordAttempts { get; private set; }
        public int ResetCalls { get; private set; }

        public CloudLocalAccountAuthSnapshot Get(Guid id)
        {
            lock (_gate)
                return _accounts[id];
        }

        public Task<CloudLocalAccountAuthSnapshot?> FindByNormalizedEmailAsync(string normalizedEmail,
            CancellationToken cancellationToken)
        {
            lock (_gate)
                return Task.FromResult(_accounts.Values.SingleOrDefault(
                    account => account.EmailNormalized == normalizedEmail));
        }

        public async Task<bool> RecordFailureAsync(Guid accountId, int expectedFailedCount, int failedCount,
            DateTimeOffset? lockoutUntil, DateTimeOffset now, CancellationToken cancellationToken)
        {
            await Task.Yield();
            lock (_gate)
            {
                RecordAttempts++;
                if (!_accounts.TryGetValue(accountId, out var account) || account.FailedCount != expectedFailedCount)
                    return false;
                _accounts[accountId] = account with { FailedCount = failedCount, LockoutUntil = lockoutUntil };
                return true;
            }
        }

        public Task ResetFailuresAsync(Guid accountId, DateTimeOffset now, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                ResetCalls++;
                if (_accounts.TryGetValue(accountId, out var account))
                    _accounts[accountId] = account with { FailedCount = 0, LockoutUntil = null };
            }
            return Task.CompletedTask;
        }

        public Task<CloudLocalAccountSessionSnapshot?> FindSessionAsync(Guid accountId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<CloudLocalBootstrapState> LoadBootstrapStateAsync(Guid tenantId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<CloudLocalMembershipSnapshot?> FindMembershipAsync(Guid tenantId, string subjectIssuer,
            string subjectId, string subjectHash, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task ApplyBootstrapAsync(CloudLocalBootstrapPlan plan, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
    [Fact]
    public async Task ExpiredLockoutStartsAFreshBurstInsteadOfEscalatingImmediately()
    {
        var account = Account(failed: 10, lockoutUntil: Now.AddMinutes(-1));
        var store = new FakeStore(account);
        var authenticator = new CloudLocalAuthenticator(store, new FakeHasher { VerifyResult = false }, new ManualClock(Now));

        var first = await authenticator.AuthenticateAsync(account.EmailNormalized, "wrong", CancellationToken.None);

        Assert.Equal(CloudLocalAuthenticationResult.Invalid, first);
        var afterExpiry = store.Get(account.Id);
        Assert.Equal(1, afterExpiry.FailedCount);
        Assert.Null(afterExpiry.LockoutUntil);

        for (var attempt = 0; attempt < 4; attempt++)
            await authenticator.AuthenticateAsync(account.EmailNormalized, "wrong", CancellationToken.None);

        var afterBurst = store.Get(account.Id);
        Assert.Equal(CloudLocalLockoutPolicy.FirstThreshold, afterBurst.FailedCount);
        Assert.Equal(Now.Add(CloudLocalLockoutPolicy.FirstLockout), afterBurst.LockoutUntil);
    }
}
