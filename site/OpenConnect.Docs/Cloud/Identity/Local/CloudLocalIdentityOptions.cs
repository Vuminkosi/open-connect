using System.Text;
using Microsoft.Extensions.Configuration;

namespace OpenConnect.Docs.Cloud;

/// <summary>
/// Resolved local identity configuration. The bootstrap password exists only in this
/// in-memory object and is never persisted, logged, audited or returned.
/// </summary>
public sealed class CloudLocalIdentityOptions
{
    public bool Enabled { get; init; }
    public string Issuer { get; init; } = string.Empty;
    public bool BootstrapEnabled { get; init; } = true;
    public string? BootstrapEmail { get; init; }
    public string? BootstrapPassword { get; init; }
    public string? BootstrapOrganizationName { get; init; }
    public bool SyncCredentials { get; init; } = true;
    public int SessionMinutes { get; init; } = CloudLocalIdentityConfiguration.DefaultSessionMinutes;

    public static CloudLocalIdentityOptions Disabled { get; } = new();
}

/// <summary>
/// Loads and validates <c>OpenConnect:Cloud:Identity:Local</c>. Validation fails closed with a
/// stable code and never echoes credential material.
/// </summary>
public static class CloudLocalIdentityConfiguration
{
    public const string SectionPath = "OpenConnect:Cloud:Identity:Local";
    public const string PublicHostKey = "OpenConnect:Cloud:Forwarding:PublicHost";
    public const string AuthorityKey = "OpenConnect:Cloud:Identity:Authority";
    public const int DefaultSessionMinutes = 480;
    public const int MaximumSessionMinutes = 43_200;
    public const int MaximumOrganizationNameLength = 200;
    private const int MaximumPasswordFileBytes = 4096;

    /// <summary>
    /// Structural validation safe to call from health checks: it never reads the password
    /// file content, only confirms that a usable source was supplied.
    /// </summary>
    public static IReadOnlyList<string> Validate(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var errors = new List<string>();
        var local = configuration.GetSection(SectionPath);
        if (!TryReadBoolean(local["Enabled"], fallback: false, out var enabled))
        {
            errors.Add(CloudLocalIdentityCodes.ConfigurationInvalid);
            return errors;
        }
        if (!enabled)
            return errors;

        // Load binds these with ReadBoolean, so readiness must reject the same malformed values
        // instead of reporting ready and then failing startup.
        if (!TryReadBoolean(local["BootstrapEnabled"], fallback: true, out _) ||
            !TryReadBoolean(local["SyncCredentials"], fallback: true, out _))
            errors.Add(CloudLocalIdentityCodes.ConfigurationInvalid);

        var configuredIssuer = local["Issuer"];
        var publicHost = configuration[PublicHostKey];
        var issuer = CloudLocalIdentityIssuer.Resolve(configuredIssuer, publicHost);
        if (string.IsNullOrWhiteSpace(configuredIssuer) && string.IsNullOrWhiteSpace(publicHost))
            errors.Add(CloudLocalIdentityCodes.PublicHostUnavailable);
        else if (string.IsNullOrWhiteSpace(issuer))
            errors.Add(CloudLocalIdentityCodes.IssuerUnavailable);
        else if (!CloudLocalIdentityIssuer.IsValid(issuer))
            errors.Add(CloudLocalIdentityCodes.IssuerInvalid);
        else if (CloudLocalIdentityIssuer.IsReserved(issuer, configuration[AuthorityKey]))
            errors.Add(CloudLocalIdentityCodes.IssuerConflict);

        var email = local["BootstrapEmail"]?.Trim();
        if (string.IsNullOrEmpty(email))
            errors.Add(CloudLocalIdentityCodes.BootstrapEmailMissing);
        else if (!CloudLocalEmail.IsValid(email))
            errors.Add(CloudLocalIdentityCodes.BootstrapEmailInvalid);

        var organization = local["BootstrapOrganizationName"]?.Trim();
        if (string.IsNullOrEmpty(organization))
            errors.Add(CloudLocalIdentityCodes.BootstrapOrganizationMissing);
        else if (organization.Length > MaximumOrganizationNameLength)
            errors.Add(CloudLocalIdentityCodes.BootstrapOrganizationInvalid);

        var inlinePassword = local["BootstrapPassword"];
        var passwordFile = local["BootstrapPasswordFile"]?.Trim();
        if (!string.IsNullOrEmpty(passwordFile))
        {
            // ReadPassword prefers the file, so a present file is the effective source. Its content
            // is intentionally not read here; readiness must not claim a strength it did not verify.
            if (!HasReadableNonEmptyFile(passwordFile))
                errors.Add(CloudLocalIdentityCodes.BootstrapPasswordUnreadable);
            else
                errors.Add(CloudLocalIdentityCodes.BootstrapPasswordNotVerified);
        }
        else if (string.IsNullOrEmpty(inlinePassword))
        {
            errors.Add(CloudLocalIdentityCodes.BootstrapPasswordMissing);
        }
        else
        {
            // Apply the same policy Load enforces at startup so a weak inline value is reported by
            // readiness/validation instead of appearing ready and then crashing the host.
            var policy = CloudLocalPasswordPolicy.Evaluate(inlinePassword, email, organization);
            if (policy != CloudLocalPasswordPolicyResult.Valid)
                errors.Add(CloudLocalPasswordPolicy.Code(policy) ?? CloudLocalIdentityCodes.BootstrapPasswordWeak);
        }

        var sessionMinutes = DefaultSessionMinutes;
        var sessionValue = local["SessionMinutes"];
        if (!string.IsNullOrWhiteSpace(sessionValue) &&
            !int.TryParse(sessionValue, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out sessionMinutes))
            errors.Add(CloudLocalIdentityCodes.SessionInvalid);
        else if (sessionMinutes is < 1 or > MaximumSessionMinutes)
            errors.Add(CloudLocalIdentityCodes.SessionInvalid);

        return errors;
    }

    /// <summary>
    /// Produces the resolved options or throws <see cref="CloudLocalIdentityConfigurationException"/>
    /// with the first stable reason code. Enforces the password policy at startup with no bypass.
    /// </summary>
    public static CloudLocalIdentityOptions Load(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var local = configuration.GetSection(SectionPath);
        if (!TryReadBoolean(local["Enabled"], fallback: false, out var enabled))
            throw new CloudLocalIdentityConfigurationException(CloudLocalIdentityCodes.ConfigurationInvalid);
        if (!enabled)
            return CloudLocalIdentityOptions.Disabled;

        // BootstrapPasswordNotVerified is a readiness signal, not a configuration error: Load reads
        // and enforces the password file itself immediately below.
        var errors = Validate(configuration)
            .Where(code => code != CloudLocalIdentityCodes.BootstrapPasswordNotVerified)
            .ToList();
        if (errors.Count > 0)
            throw new CloudLocalIdentityConfigurationException(errors[0]);

        var email = local["BootstrapEmail"]!.Trim();
        var organization = local["BootstrapOrganizationName"]!.Trim();
        var password = ReadPassword(local);
        var policy = CloudLocalPasswordPolicy.Evaluate(password, email, organization);
        if (policy != CloudLocalPasswordPolicyResult.Valid)
            throw new CloudLocalIdentityConfigurationException(
                CloudLocalPasswordPolicy.Code(policy) ?? CloudLocalIdentityCodes.BootstrapPasswordWeak);

        return new CloudLocalIdentityOptions
        {
            Enabled = true,
            Issuer = CloudLocalIdentityIssuer.Resolve(local["Issuer"], configuration[PublicHostKey])!,
            BootstrapEnabled = ReadBoolean(local, "BootstrapEnabled", fallback: true),
            BootstrapEmail = email,
            BootstrapPassword = password,
            BootstrapOrganizationName = organization,
            SyncCredentials = ReadBoolean(local, "SyncCredentials", fallback: true),
            SessionMinutes = ReadSessionMinutes(local),
        };
    }

    private static bool TryReadBoolean(string? raw, bool fallback, out bool value)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            value = fallback;
            return true;
        }
        return bool.TryParse(raw.Trim(), out value);
    }

    private static bool ReadBoolean(IConfigurationSection local, string key, bool fallback) =>
        TryReadBoolean(local[key], fallback, out var value)
            ? value
            : throw new CloudLocalIdentityConfigurationException(CloudLocalIdentityCodes.ConfigurationInvalid);

    private static int ReadSessionMinutes(IConfigurationSection local)
    {
        var raw = local["SessionMinutes"];
        if (string.IsNullOrWhiteSpace(raw))
            return DefaultSessionMinutes;
        if (int.TryParse(raw, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var minutes) &&
            minutes is >= 1 and <= MaximumSessionMinutes)
            return minutes;
        throw new CloudLocalIdentityConfigurationException(CloudLocalIdentityCodes.SessionInvalid);
    }

    private static string ReadPassword(IConfigurationSection local)
    {
        var passwordFile = local["BootstrapPasswordFile"]?.Trim();
        if (!string.IsNullOrEmpty(passwordFile))
            return ReadPasswordFile(passwordFile);
        var inline = local["BootstrapPassword"];
        if (string.IsNullOrEmpty(inline))
            throw new CloudLocalIdentityConfigurationException(CloudLocalIdentityCodes.BootstrapPasswordMissing);
        return inline;
    }

    private static string ReadPasswordFile(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                MaximumPasswordFileBytes, FileOptions.SequentialScan);
            var buffer = new byte[MaximumPasswordFileBytes + 1];
            var length = 0;
            while (length < buffer.Length)
            {
                var read = stream.Read(buffer, length, buffer.Length - length);
                if (read == 0)
                    break;
                length += read;
            }
            if (length is 0 or > MaximumPasswordFileBytes)
                throw new CloudLocalIdentityConfigurationException(CloudLocalIdentityCodes.BootstrapPasswordUnreadable);
            return Encoding.UTF8.GetString(buffer, 0, length).TrimEnd('\r', '\n');
        }
        catch (CloudLocalIdentityConfigurationException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new CloudLocalIdentityConfigurationException(CloudLocalIdentityCodes.BootstrapPasswordUnreadable);
        }
    }

    private static bool HasReadableNonEmptyFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length is > 0 and <= MaximumPasswordFileBytes;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }
}
