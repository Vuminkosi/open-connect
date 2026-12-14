using System.Globalization;
using System.Text;

namespace OpenConnect.Docs.Cloud;

/// <summary>
/// Canonical e-mail handling shared by sign-in and bootstrap so a stored account can
/// always be found again regardless of case or Unicode composition.
/// </summary>
public static class CloudLocalEmail
{
    public const int MaximumLength = 320;
    private const int MaximumLocalPartLength = 64;

    /// <summary>
    /// Trim, Unicode-normalize (Form C) and lowercase invariantly. The result is what is
    /// persisted in <c>EmailNormalized</c> and what every lookup uses.
    /// </summary>
    public static string Normalize(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value.Normalize(NormalizationForm.FormC).Trim().ToLowerInvariant();
    }

    /// <summary>Preserves the caller's spelling for display while trimming surrounding whitespace.</summary>
    public static string Display(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value.Normalize(NormalizationForm.FormC).Trim();
    }

    public static bool IsValid(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;
        var email = value.Normalize(NormalizationForm.FormC).Trim();
        if (email.Length is < 3 or > MaximumLength)
            return false;
        if (email.Any(character => char.IsControl(character) || char.IsWhiteSpace(character)))
            return false;
        var at = email.IndexOf('@', StringComparison.Ordinal);
        if (at <= 0 || at != email.LastIndexOf('@') || at == email.Length - 1)
            return false;
        var local = email[..at];
        var domain = email[(at + 1)..];
        if (local.Length is < 1 or > MaximumLocalPartLength)
            return false;
        if (local[0] == '.' || local[^1] == '.' || local.Contains("..", StringComparison.Ordinal))
            return false;
        if (domain[0] == '.' || domain[^1] == '.' || domain.Contains("..", StringComparison.Ordinal))
            return false;
        return domain.Contains('.', StringComparison.Ordinal);
    }

    /// <summary>The portion before <c>@</c>, used only for password-policy identity comparison.</summary>
    public static string? LocalPart(string normalizedEmail)
    {
        var at = normalizedEmail.IndexOf('@', StringComparison.Ordinal);
        return at > 0 ? normalizedEmail[..at] : null;
    }

    public static string ToSubjectId(Guid accountId) => accountId.ToString("N", CultureInfo.InvariantCulture);
}
