namespace OpenConnect.Docs.Cloud;

public enum CloudLocalAuthenticationStatus
{
    Succeeded,
    InvalidCredentials,
    LockedOut,
}

public sealed record CloudLocalAuthenticationResult(
    CloudLocalAuthenticationStatus Status,
    CloudLocalAccountAuthSnapshot? Account)
{
    public static CloudLocalAuthenticationResult Invalid { get; } = new(CloudLocalAuthenticationStatus.InvalidCredentials, null);
    public static CloudLocalAuthenticationResult LockedOut { get; } = new(CloudLocalAuthenticationStatus.LockedOut, null);

    public static CloudLocalAuthenticationResult Success(CloudLocalAccountAuthSnapshot account) =>
        new(CloudLocalAuthenticationStatus.Succeeded, account);
}

/// <summary>
/// Validates local credentials with constant-shape behaviour: unknown accounts still perform a
/// full password verification against a dummy hash, and lockout is applied through atomic
/// increments. The caller always returns the same generic message for every failure.
/// </summary>
public sealed class CloudLocalAuthenticator(
    ICloudLocalAccountStore store,
    ICloudLocalPasswordHasher hasher,
    TimeProvider clock)
{
    private const int MaximumConcurrencyAttempts = 3;

    public async Task<CloudLocalAuthenticationResult> AuthenticateAsync(
        string normalizedEmail, string password, CancellationToken cancellationToken)
    {
        var email = CloudLocalEmail.Normalize(normalizedEmail);
        var account = await store.FindByNormalizedEmailAsync(email, cancellationToken);
        if (account is null)
        {
            hasher.PerformDummyVerification(password);
            return CloudLocalAuthenticationResult.Invalid;
        }

        var now = clock.GetUtcNow();
        var verified = hasher.Verify(account.PasswordHash, password);

        if (account.LockoutUntil is { } lockoutUntil && lockoutUntil > now)
            return CloudLocalAuthenticationResult.LockedOut;

        if (!verified)
        {
            await RecordFailureAsync(account, now, cancellationToken);
            return CloudLocalAuthenticationResult.Invalid;
        }

        if (account.FailedCount != 0 || account.LockoutUntil is not null)
            await store.ResetFailuresAsync(account.Id, now, cancellationToken);
        return CloudLocalAuthenticationResult.Success(account);
    }

    private async Task RecordFailureAsync(
        CloudLocalAccountAuthSnapshot account, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var current = account;
        for (var attempt = 0; attempt < MaximumConcurrencyAttempts; attempt++)
        {
            // An expired lockout starts a fresh burst: the stored failure count belongs to the
            // previous attempt window and must not immediately re-lock on the next single failure.
            var baseline = HasExpiredLockout(current, now) ? 0 : current.FailedCount;
            var (failedCount, lockoutUntil) = CloudLocalLockoutPolicy.Evaluate(baseline, now);
            if (await store.RecordFailureAsync(current.Id, current.FailedCount, failedCount, lockoutUntil, now,
                    cancellationToken))
                return;
            var reloaded = await store.FindByNormalizedEmailAsync(current.EmailNormalized, cancellationToken);
            if (reloaded is null)
                return;
            current = reloaded;
        }
    }

    private static bool HasExpiredLockout(CloudLocalAccountAuthSnapshot account, DateTimeOffset now) =>
        account.LockoutUntil is { } lockoutUntil && lockoutUntil <= now;
}
