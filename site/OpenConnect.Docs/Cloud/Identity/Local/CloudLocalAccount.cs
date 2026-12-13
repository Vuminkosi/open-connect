namespace OpenConnect.Docs.Cloud;

/// <summary>
/// App-local password credential for the cloud control plane. Tenant authorization is not
/// stored here; it remains in <c>cloud.memberships</c> and is resolved from the account identity.
/// </summary>
public sealed class CloudLocalAccount
{
    public Guid Id { get; set; }
    /// <summary>Canonicalized e-mail address used as the unique sign-in identifier.</summary>
    public required string EmailNormalized { get; set; }
    /// <summary>Original e-mail address preserved for display.</summary>
    public required string EmailDisplay { get; set; }
    /// <summary>Versioned PBKDF2 password hash string.</summary>
    public required string PasswordHash { get; set; }
    /// <summary>Opaque 64-character stamp used to invalidate issued credentials.</summary>
    public required string SecurityStamp { get; set; }
    /// <summary>Marks the single account provisioned by bootstrap; at most one row may be set.</summary>
    public bool IsBootstrap { get; set; }
    public int FailedCount { get; set; }
    public DateTimeOffset? LockoutUntil { get; set; }
    public DateTimeOffset? LastFailedAt { get; set; }
    public DateTimeOffset PasswordUpdatedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
