using System.Security.Claims;
using OpenConnect.Docs.Cloud;
using Xunit;

namespace OpenConnect.Docs.Tests;

public sealed class CloudLocalSessionValidatorTests
{
    private const string Issuer = "local:app.example.com";
    private static readonly Guid AccountId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    [Fact]
    public async Task ACurrentStampForTheConfiguredIssuerIsValid()
    {
        var account = Account("current-stamp");
        var store = new FakeStore { Session = new CloudLocalAccountSessionSnapshot(account.Id, "current-stamp") };
        var validator = new CloudLocalSessionValidator(store, Options());

        var result = await validator.ValidateAsync(Principal(account, Issuer), Issuer, CancellationToken.None);

        Assert.Equal(CloudLocalSessionValidation.Valid, result);
        Assert.Equal(1, store.FindCalls);
    }

    [Fact]
    public async Task AnUnknownAccountIsInvalid()
    {
        var store = new FakeStore { Session = null };
        var validator = new CloudLocalSessionValidator(store, Options());

        var result = await validator.ValidateAsync(Principal(Account("stamp"), Issuer), Issuer, CancellationToken.None);

        Assert.Equal(CloudLocalSessionValidation.Invalid, result);
    }

    [Fact]
    public async Task ARotatedStampIsInvalid()
    {
        var store = new FakeStore { Session = new CloudLocalAccountSessionSnapshot(AccountId, "rotated-stamp") };
        var validator = new CloudLocalSessionValidator(store, Options());

        var result = await validator.ValidateAsync(Principal(Account("old-stamp"), Issuer), Issuer, CancellationToken.None);

        Assert.Equal(CloudLocalSessionValidation.Invalid, result);
    }

    [Fact]
    public async Task AStaleOrWrongIssuerIsInvalidWithoutAStoreLookup()
    {
        var store = new FakeStore { Session = new CloudLocalAccountSessionSnapshot(AccountId, "stamp") };
        var validator = new CloudLocalSessionValidator(store, Options());

        var result = await validator.ValidateAsync(Principal(Account("stamp"), "local:other.example.com"),
            "local:other.example.com", CancellationToken.None);

        Assert.Equal(CloudLocalSessionValidation.Invalid, result);
        Assert.Equal(0, store.FindCalls);
        Assert.Equal(CloudLocalSessionValidation.Invalid,
            await validator.ValidateAsync(Principal(Account("stamp"), Issuer), null, CancellationToken.None));
    }

    [Fact]
    public async Task ALocallyDisabledProviderRejectsTheSessionWithoutAStoreLookup()
    {
        var store = new FakeStore { Session = new CloudLocalAccountSessionSnapshot(AccountId, "stamp") };
        var validator = new CloudLocalSessionValidator(store, new CloudLocalIdentityOptions
        {
            Enabled = false,
            Issuer = Issuer,
            SessionMinutes = 60,
        });

        var result = await validator.ValidateAsync(Principal(Account("stamp"), Issuer), Issuer, CancellationToken.None);

        Assert.Equal(CloudLocalSessionValidation.Invalid, result);
        Assert.Equal(0, store.FindCalls);
    }

    [Fact]
    public async Task AStoreFailureFailsClosed()
    {
        var store = new FakeStore { Failure = new TimeoutException("database timed out") };
        var validator = new CloudLocalSessionValidator(store, Options());

        var result = await validator.ValidateAsync(Principal(Account("stamp"), Issuer), Issuer, CancellationToken.None);

        Assert.Equal(CloudLocalSessionValidation.Invalid, result);
    }

    [Fact]
    public async Task ACancelledRequestIsNotSwallowedAsAnInvalidSession()
    {
        var store = new FakeStore { Failure = new OperationCanceledException() };
        var validator = new CloudLocalSessionValidator(store, Options());
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            validator.ValidateAsync(Principal(Account("stamp"), Issuer), Issuer, cancellation.Token));
    }

    [Fact]
    public async Task MissingOrTamperedClaimsAreInvalidWithoutAStoreLookup()
    {
        var store = new FakeStore { Session = new CloudLocalAccountSessionSnapshot(AccountId, "stamp") };
        var validator = new CloudLocalSessionValidator(store, Options());

        var missingStamp = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, AccountId.ToString("N")),
        ], "OpenConnect.Cloud.Local"));
        var invalidSubject = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, "not-a-guid"),
            new Claim(CloudLocalSession.SecurityStampClaim, "stamp", ClaimValueTypes.String, CloudLocalSession.ClaimIssuer),
        ], "OpenConnect.Cloud.Local"));

        Assert.Equal(CloudLocalSessionValidation.Invalid,
            await validator.ValidateAsync(missingStamp, Issuer, CancellationToken.None));
        Assert.Equal(CloudLocalSessionValidation.Invalid,
            await validator.ValidateAsync(invalidSubject, Issuer, CancellationToken.None));
        Assert.Equal(0, store.FindCalls);
    }

    private static CloudLocalIdentityOptions Options() => new()
    {
        Enabled = true,
        Issuer = Issuer,
        SessionMinutes = 60,
    };

    private static CloudLocalAccountAuthSnapshot Account(string stamp) =>
        new(AccountId, "user@example.com", "User@Example.com", "hash", stamp, 0, null);

    private static ClaimsPrincipal Principal(CloudLocalAccountAuthSnapshot account, string issuer) =>
        new(CloudLocalSession.CreateIdentity(account, issuer));

    private sealed class FakeStore : ICloudLocalAccountStore
    {
        public CloudLocalAccountSessionSnapshot? Session { get; set; }
        public Exception? Failure { get; set; }
        public int FindCalls { get; private set; }

        public Task<CloudLocalAccountSessionSnapshot?> FindSessionAsync(Guid accountId,
            CancellationToken cancellationToken)
        {
            FindCalls++;
            return Failure is null
                ? Task.FromResult(Session)
                : Task.FromException<CloudLocalAccountSessionSnapshot?>(Failure);
        }

        public Task<CloudLocalAccountAuthSnapshot?> FindByNormalizedEmailAsync(string normalizedEmail,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> RecordFailureAsync(Guid accountId, int expectedFailedCount, int failedCount,
            DateTimeOffset? lockoutUntil, DateTimeOffset now, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task ResetFailuresAsync(Guid accountId, DateTimeOffset now, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<CloudLocalBootstrapState> LoadBootstrapStateAsync(Guid tenantId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<CloudLocalMembershipSnapshot?> FindMembershipAsync(Guid tenantId, string subjectIssuer,
            string subjectId, string subjectHash, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task ApplyBootstrapAsync(CloudLocalBootstrapPlan plan, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
