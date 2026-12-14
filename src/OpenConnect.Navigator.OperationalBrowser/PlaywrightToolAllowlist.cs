using System.Text.Json;
using System.Text.RegularExpressions;
using OpenConnect.Navigator;

namespace OpenConnect.Navigator.Playwright;

/// <summary>Resolved DOM element attributes inspected before filling or selecting input.</summary>
public sealed record PlaywrightElementMetadata(
    string? Type = null,
    string? Autocomplete = null,
    string? Name = null,
    string? Id = null,
    string? AriaLabel = null);

/// <summary>Maps Navigator's constrained actions to the reviewed Playwright MCP surface.</summary>
/// <remarks>
/// Reviewed against Playwright MCP 1.x tool names. Keep this list pinned to the integration's reviewed version.
/// Fill and Select are denied with <c>sensitive_input_denied</c> when the target descriptor text, resolved element
/// attributes (<c>type="password"</c>, sensitive <c>autocomplete</c> tokens, credential-like <c>name</c>/<c>id</c>/<c>aria-label</c>),
/// or supplied value look like credentials or secrets.
/// </remarks>
public static class PlaywrightToolAllowlist
{
    private static readonly IReadOnlyDictionary<NavigatorActionType, string> Tools =
        new Dictionary<NavigatorActionType, string>
        {
            [NavigatorActionType.Observe] = "browser_snapshot",
            [NavigatorActionType.Navigate] = "browser_navigate",
            [NavigatorActionType.Click] = "browser_click",
            [NavigatorActionType.Fill] = "browser_type",
            [NavigatorActionType.Select] = "browser_select_option",
            [NavigatorActionType.Scroll] = "browser_wait_for",
            [NavigatorActionType.Capture] = "browser_take_screenshot"
        };

    /// <summary>Resolves an action only when its arguments satisfy the facade's fail-closed rules.</summary>
    public static bool TryResolve(NavigatorActionType action, JsonElement arguments, Uri? approvedOrigin,
        bool screenshotConsent, out string toolName, out string denialReason)
        => TryResolve(action, arguments, approvedOrigin, screenshotConsent, null, out toolName, out _, out denialReason);

    /// <summary>Resolves an action and returns only its validated, normalized arguments.</summary>
    public static bool TryResolve(NavigatorActionType action, JsonElement arguments, Uri? approvedOrigin,
        bool screenshotConsent, out string toolName, out JsonElement normalizedArguments, out string denialReason)
        => TryResolve(action, arguments, approvedOrigin, screenshotConsent, null, out toolName, out normalizedArguments, out denialReason);

    /// <summary>Resolves an action using both caller arguments and resolved DOM element attributes.</summary>
    public static bool TryResolve(NavigatorActionType action, JsonElement arguments, Uri? approvedOrigin,
        bool screenshotConsent, PlaywrightElementMetadata? targetElement, out string toolName,
        out JsonElement normalizedArguments, out string denialReason)
    {
        toolName = string.Empty;
        normalizedArguments = default;
        denialReason = "action_not_allowed";
        if (!Tools.TryGetValue(action, out var candidate))
            return false;
        if (arguments.ValueKind != JsonValueKind.Object)
        { denialReason = "invalid_arguments"; return false; }

        var allowedProperties = action switch
        {
            NavigatorActionType.Observe or NavigatorActionType.Capture => Array.Empty<string>(),
            NavigatorActionType.Navigate => new[] { "url" },
            NavigatorActionType.Click => new[] { "target" },
            NavigatorActionType.Fill or NavigatorActionType.Select => new[] { "target", "value" },
            NavigatorActionType.Scroll => new[] { "timeout" },
            _ => Array.Empty<string>()
        };
        if (arguments.EnumerateObject().Any(p => !allowedProperties.Contains(p.Name, StringComparer.Ordinal)) ||
            allowedProperties.Any(name => arguments.EnumerateObject().Count(p => p.NameEquals(name)) > 1))
        { denialReason = "invalid_arguments"; return false; }

        var normalized = new Dictionary<string, object>();
        if (action == NavigatorActionType.Navigate)
        {
            if (!TryGetString(arguments, "url", out var rawUrl) || !Uri.TryCreate(rawUrl, UriKind.Absolute, out var url) ||
                url.Scheme is not ("http" or "https") || approvedOrigin is null ||
                !SameOrigin(url, approvedOrigin))
            { denialReason = "origin_not_approved"; return false; }
            normalized["url"] = url.AbsoluteUri;
        }

        if (action == NavigatorActionType.Click && !HasTarget(arguments))
        { denialReason = "explicit_target_required"; return false; }
        if (action == NavigatorActionType.Click && TryGetString(arguments, "target", out var clickTarget))
            normalized["target"] = clickTarget.Trim();

        if (action == NavigatorActionType.Fill)
        {
            if (!HasTarget(arguments) || !TryGetString(arguments, "value", out var fillValue))
            { denialReason = "explicit_target_required"; return false; }
            TryGetString(arguments, "target", out var fillTarget);
            if (IsCredentialLikeTarget(fillTarget) || IsSensitiveElement(targetElement) || IsSecretLikeValue(fillValue))
            { denialReason = "sensitive_input_denied"; return false; }
            normalized["target"] = fillTarget.Trim();
            normalized["value"] = fillValue;
        }
        if (action == NavigatorActionType.Select)
        {
            if (!HasTarget(arguments) || !TryGetString(arguments, "value", out var selectValue))
            { denialReason = "invalid_arguments"; return false; }
            TryGetString(arguments, "target", out var selectTarget);
            if (IsCredentialLikeTarget(selectTarget) || IsSensitiveElement(targetElement) || IsSecretLikeValue(selectValue))
            { denialReason = "sensitive_input_denied"; return false; }
            normalized["target"] = selectTarget.Trim();
            normalized["value"] = selectValue.Trim();
        }

        if (action == NavigatorActionType.Capture && !screenshotConsent)
        { denialReason = "capture_consent_required"; return false; }

        if (action == NavigatorActionType.Scroll)
        {
            if (!arguments.TryGetProperty("timeout", out var timeout) || !timeout.TryGetInt32(out var milliseconds) ||
                milliseconds is < 0 or > 10_000)
            { denialReason = "wait_timeout_out_of_range"; return false; }
            normalized["timeout"] = milliseconds;
        }

        toolName = candidate;
        normalizedArguments = JsonSerializer.SerializeToElement(normalized);
        denialReason = string.Empty;
        return true;
    }

    /// <summary>Returns <see langword="true"/> when resolved element attributes indicate a password or credential input.</summary>
    public static bool IsSensitiveElement(PlaywrightElementMetadata? element)
    {
        if (element is null)
            return false;
        if (string.Equals(element.Type?.Trim(), "password", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!string.IsNullOrWhiteSpace(element.Autocomplete))
        {
            foreach (var token in element.Autocomplete.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                if (SensitiveAutocompleteTokens.Contains(token))
                    return true;
            }
        }

        return (!string.IsNullOrWhiteSpace(element.Name) && IsCredentialLikeTarget(element.Name)) ||
               (!string.IsNullOrWhiteSpace(element.Id) && IsCredentialLikeTarget(element.Id)) ||
               (!string.IsNullOrWhiteSpace(element.AriaLabel) && IsCredentialLikeTarget(element.AriaLabel));
    }

    private static bool TryGetString(JsonElement value, string property, out string result)
    {
        result = string.Empty;
        if (!value.TryGetProperty(property, out var element) || element.ValueKind != JsonValueKind.String)
            return false;
        result = element.GetString() ?? string.Empty;
        return true;
    }

    private static bool HasTarget(JsonElement value) =>
        TryGetString(value, "target", out var target) && !string.IsNullOrWhiteSpace(target);

    private static bool SameOrigin(Uri requested, Uri approved) =>
        string.Equals(requested.Scheme, approved.Scheme, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(requested.Host, approved.Host, StringComparison.OrdinalIgnoreCase) && requested.Port == approved.Port;

    private static readonly HashSet<string> SensitiveAutocompleteTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "current-password",
        "new-password",
        "one-time-code",
        "cc-number",
        "cc-csc",
        "cc-exp",
        "cc-exp-month",
        "cc-exp-year",
        "cc-name",
        "cc-given-name",
        "cc-additional-name",
        "cc-family-name",
        "cc-type"
    };

    // Matched anywhere in the target after separators are removed, so "API key", "api_key" and "apiKey" match.
    private static readonly string[] CredentialTerms =
    [
        "password", "passcode", "passwd", "secret", "token", "credential", "apikey", "privatekey",
        "onetimecode", "onetimepassword", "cardnumber", "securitycode", "socialsecurity",
        "passphrase", "verificationcode", "authcode", "authenticationcode", "recoverycode", "securityanswer",
        "creditcard", "debitcard"
    ];

    // Short abbreviations are matched only as whole words to avoid hits inside ordinary words (e.g. "footprint").
    private static readonly string[] CredentialWords = ["otp", "pin", "cvv", "cvv2", "cvc", "cvc2", "ssn", "pwd", "2fa", "mfa"];

    private static readonly Regex SecretValueRegex = new(
        @"(?:-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----)|(?:eyJ[A-Za-z0-9_-]{5,}\.eyJ[A-Za-z0-9_-]{5,}\.[A-Za-z0-9_-]{5,})|(?:\b(?:sk-(?:proj-|live-|test-)?[A-Za-z0-9_-]{16,}|sk_(?:live|test)_[A-Za-z0-9]{16,}|ghp_[A-Za-z0-9]{20,}|gho_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|AKIA[0-9A-Z]{16}|xox[baprs]-[A-Za-z0-9-]{10,}|AIza[0-9A-Za-z_-]{35})\b)|(?:\b\d{3}-\d{2}-\d{4}\b)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex CardCandidateRegex = new(
        @"(?<!\d)(?:\d[ -]?){13,19}(?!\d)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static bool IsSecretLikeValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;
        if (SecretValueRegex.IsMatch(value))
            return true;
        foreach (Match match in CardCandidateRegex.Matches(value))
        {
            var digits = match.Value.Where(char.IsAsciiDigit).ToArray();
            if (digits.Length is >= 13 and <= 19 && PassesLuhn(digits))
                return true;
        }

        return false;
    }

    private static bool PassesLuhn(char[] digits)
    {
        var sum = 0;
        var alternate = false;
        for (var i = digits.Length - 1; i >= 0; i--)
        {
            var n = digits[i] - '0';
            if (alternate)
            {
                n *= 2;
                if (n > 9)
                    n -= 9;
            }
            sum += n;
            alternate = !alternate;
        }

        return sum % 10 == 0;
    }

    private static bool IsCredentialLikeTarget(string target)
    {
        var compact = new string(target.Where(char.IsLetterOrDigit).ToArray());
        if (CredentialTerms.Any(term => compact.Contains(term, StringComparison.OrdinalIgnoreCase)))
            return true;
        var words = SplitWords(target);
        return words.Any(word => CredentialWords.Contains(word, StringComparer.OrdinalIgnoreCase));
    }

    private static List<string> SplitWords(string text)
    {
        var words = new List<string>();
        var start = -1;
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsLetterOrDigit(text[i]))
            {
                if (start < 0)
                    start = i;
            }
            else if (start >= 0)
            {
                words.Add(text[start..i]);
                start = -1;
            }
        }
        if (start >= 0)
            words.Add(text[start..]);
        return words;
    }
}

// This type retains its historical namespace after consolidation into the surviving OperationalBrowser project.
