namespace OpenConnect.Docs.Cloud;

/// <summary>
/// Stable, non-secret reason codes for local identity configuration and provisioning failures.
/// These codes are safe to return from health endpoints and to record in audit/log output.
/// </summary>
public static class CloudLocalIdentityCodes
{
    public const string IssuerUnavailable = "local_identity_issuer_unavailable";
    public const string IssuerInvalid = "local_identity_issuer_invalid";
    public const string IssuerConflict = "local_identity_issuer_conflict";
    public const string PublicHostUnavailable = "local_identity_public_host_unavailable";
    public const string BootstrapEmailMissing = "local_identity_bootstrap_email_missing";
    public const string BootstrapEmailInvalid = "local_identity_bootstrap_email_invalid";
    public const string BootstrapPasswordMissing = "local_identity_bootstrap_password_missing";
    public const string BootstrapPasswordUnreadable = "local_identity_bootstrap_password_file_unreadable";
    public const string BootstrapPasswordWeak = "local_identity_bootstrap_password_weak";
    public const string BootstrapPasswordNotVerified = "local_identity_bootstrap_password_not_verified";
    public const string BootstrapOrganizationMissing = "local_identity_bootstrap_organization_missing";
    public const string BootstrapOrganizationInvalid = "local_identity_bootstrap_organization_invalid";
    public const string SessionInvalid = "local_identity_session_invalid";
    public const string ConfigurationInvalid = "local_identity_configuration_invalid";
    public const string DatabaseUnavailable = "local_identity_database_unavailable";
    public const string BootstrapAmbiguous = "local_identity_bootstrap_ambiguous";
    public const string BootstrapEmailConflict = "local_identity_bootstrap_email_conflict";
    public const string BootstrapWriteConflict = "local_identity_bootstrap_write_conflict";
    public const string PasswordTooShort = "local_password_too_short";
    public const string PasswordIsCommon = "local_password_is_common";
    public const string PasswordMatchesIdentity = "local_password_matches_identity";
    public const string PasswordMissing = "local_password_missing";
}

/// <summary>
/// Raised when local identity configuration is enabled but unsafe or incomplete.
/// The message is intentionally the stable code only; it never contains credential material.
/// </summary>
public sealed class CloudLocalIdentityConfigurationException(string code) : InvalidOperationException(code)
{
    public string Code { get; } = code;
}
