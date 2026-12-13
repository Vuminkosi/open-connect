namespace OpenConnect.Docs.Cloud;

public enum CloudLocalPasswordPolicyResult
{
    Valid,
    Missing,
    TooShort,
    IsCommon,
    MatchesIdentity,
}

/// <summary>
/// Password policy enforced at startup (bootstrap credentials) and at any future change time.
/// There is intentionally no "allow weak" switch.
/// </summary>
public static class CloudLocalPasswordPolicy
{
    public const int MinimumLength = 12;

    /// <summary>
    /// Rejected values, not credentials or defaults. The list exists so operators cannot
    /// bootstrap with a trivially guessable password.
    /// </summary>
    private static readonly HashSet<string> RejectedValues = new(StringComparer.OrdinalIgnoreCase)
    {
        "password", "password1", "password12", "password123", "password1234",
        "123456789012", "1234567890123", "qwertyuiop12", "qwerty123456",
        "letmein12345", "welcome12345", "changeme1234",
        "iloveyou1234", "monkey123456", "dragon123456", "abcdefghijkl",
        "aaaaaaaaaaaa", "111111111111",
    };

    public static CloudLocalPasswordPolicyResult Evaluate(string? password, string? email, string? organizationName)
    {
        if (string.IsNullOrEmpty(password))
            return CloudLocalPasswordPolicyResult.Missing;
        if (password.Length < MinimumLength)
            return CloudLocalPasswordPolicyResult.TooShort;
        if (RejectedValues.Contains(password))
            return CloudLocalPasswordPolicyResult.IsCommon;

        // Compare against the identity values a caller can trivially discover.
        if (Matches(password, email) || Matches(password, organizationName))
            return CloudLocalPasswordPolicyResult.MatchesIdentity;
        if (email is not null)
        {
            var normalized = CloudLocalEmail.Normalize(email);
            if (Matches(password, CloudLocalEmail.LocalPart(normalized)))
                return CloudLocalPasswordPolicyResult.MatchesIdentity;
        }
        return CloudLocalPasswordPolicyResult.Valid;
    }

    public static string? Code(CloudLocalPasswordPolicyResult result) => result switch
    {
        CloudLocalPasswordPolicyResult.Valid => null,
        CloudLocalPasswordPolicyResult.Missing => CloudLocalIdentityCodes.PasswordMissing,
        CloudLocalPasswordPolicyResult.TooShort => CloudLocalIdentityCodes.PasswordTooShort,
        CloudLocalPasswordPolicyResult.IsCommon => CloudLocalIdentityCodes.PasswordIsCommon,
        CloudLocalPasswordPolicyResult.MatchesIdentity => CloudLocalIdentityCodes.PasswordMatchesIdentity,
        _ => CloudLocalIdentityCodes.BootstrapPasswordWeak,
    };

    private static bool Matches(string password, string? value) =>
        !string.IsNullOrEmpty(value) && string.Equals(password, value.Trim(), StringComparison.OrdinalIgnoreCase);
}
