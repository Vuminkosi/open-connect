namespace OpenConnect.Docs.Cloud;

/// <summary>
/// Consecutive-failure lockout policy. Within one failure burst, five consecutive failures lock
/// the account for five minutes. <see cref="CloudLocalAuthenticator"/> treats an expired lockout
/// as the start of a fresh burst, so <c>FailedCount</c> resets instead of accumulating across
/// windows: the ten-failure → fifteen-minute tier below cannot be reached through sign-in.
/// <para>
/// That tier is deliberately not restored. An unauthenticated actor who could keep the counter
/// growing across windows could hold the only administrator locked out indefinitely, which is a
/// denial of service on the only local recovery path. The <see cref="EscalatedThreshold"/> and
/// <see cref="MaximumLockout"/> members remain as the pure policy primitive and are exercised
/// directly by unit tests; they must not be reached from an unauthenticated path, and only a
/// future caller able to supply a trusted cross-window count may use them.
/// </para>
/// <para>
/// Compensating controls: the bootstrap password must be at least twelve characters and is
/// rejected when common or derived from the account identity; sign-in is limited to five
/// attempts per five minutes per client; a global sign-in concurrency gate bounds parallel
/// verifications; and every attempt pays the full high-cost PBKDF2 hash.
/// </para>
/// </summary>
public static class CloudLocalLockoutPolicy
{
    public const int FirstThreshold = 5;

    /// <summary>
    /// Cross-window escalation tier retained for the pure policy primitive only. The authenticator
    /// resets the counter after an expired lockout, so this threshold is not reachable from sign-in.
    /// </summary>
    public const int EscalatedThreshold = 10;
    public const int MaximumTrackedFailures = 1000;
    public static readonly TimeSpan FirstLockout = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Lockout duration for <see cref="EscalatedThreshold"/>. Not reachable through sign-in for the
    /// denial-of-service reason documented on the type; retained with the escalation tier.
    /// </summary>
    public static readonly TimeSpan MaximumLockout = TimeSpan.FromMinutes(15);

    public static (int FailedCount, DateTimeOffset? LockoutUntil) Evaluate(int currentFailedCount, DateTimeOffset now)
    {
        var next = currentFailedCount switch
        {
            < 0 => 1,
            >= MaximumTrackedFailures => MaximumTrackedFailures,
            _ => currentFailedCount + 1,
        };
        DateTimeOffset? lockoutUntil = next >= EscalatedThreshold
            ? now.Add(MaximumLockout)
            : next >= FirstThreshold
                ? now.Add(FirstLockout)
                : null;
        return (next, lockoutUntil);
    }
}
