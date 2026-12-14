namespace OpenConnect.Docs.Cloud;

/// <summary>
/// Server-side return-URL validation. Only same-site <c>/cloud*</c> paths are accepted; absolute
/// URLs, protocol-relative paths, backslashes, control characters and sign-in loops are rejected.
/// </summary>
public static class CloudLocalReturnUrl
{
    public const string Default = "/cloud";
    private const int MaximumLength = 2048;

    public static string Resolve(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaximumLength)
            return Default;
        if (value.Any(char.IsControl))
            return Default;
        if (!value.StartsWith("/cloud", StringComparison.Ordinal))
            return Default;
        if (value.StartsWith("//", StringComparison.Ordinal))
            return Default;
        if (value.Contains('\\', StringComparison.Ordinal))
            return Default;
        if (value.Contains("://", StringComparison.Ordinal))
            return Default;
        if (Uri.TryCreate(value, UriKind.Absolute, out var absolute) && !absolute.IsFile)
            return Default;
        if (value.Length > "/cloud".Length && value["/cloud".Length] is not ('/' or '?' or '#'))
            return Default;
        if (value.StartsWith("/cloud/sign-in", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("/cloud/signin-oidc", StringComparison.OrdinalIgnoreCase))
            return Default;
        return value;
    }
}
