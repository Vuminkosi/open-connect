using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace OpenConnect.Docs.Cloud;

public sealed record CloudComponentReadiness(
    string Component,
    bool Configured,
    bool Ready,
    string Status);

public sealed record CloudReleaseReadinessReport(
    string Status,
    bool Ready,
    DateTimeOffset CheckedAtUtc,
    IReadOnlyList<CloudComponentReadiness> Components);

public sealed class CloudReadinessService(IDbContextFactory<CloudControlPlaneDbContext> contextFactory, CloudIdentityDiscoveryProbe? identityProbe = null)
{
    public async Task<bool> IsReadyAsync(CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await db.Database.CanConnectAsync(cancellationToken) && db.Database.GetMigrations().Any() &&
            !(await db.Database.GetPendingMigrationsAsync(cancellationToken)).Any();
    }

    /// <summary>
    /// Evaluates consolidated operational release readiness, strictly separating
    /// configured/entitled state from observed live readiness.
    /// </summary>
    public async Task<CloudReleaseReadinessReport> GetReleaseReadinessAsync(
        IConfiguration configuration,
        bool databaseConfigured,
        CancellationToken cancellationToken)
    {
        var components = new List<CloudComponentReadiness>();
        var dbReady = false;
        if (databaseConfigured)
        {
            try
            {
                dbReady = await IsReadyAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                dbReady = false;
            }
        }
        components.Add(new CloudComponentReadiness(
            "cloudDatabase",
            databaseConfigured,
            dbReady,
            !databaseConfigured ? "unconfigured" : dbReady ? "ready" : "unavailable"));

        var configErrors = CloudReleaseConfigurationValidator.Validate(configuration);
        var trustConfigured = configuration.GetValue<bool>("OpenConnect:Cloud:GatewayTrust:Enabled") &&
            configuration.GetValue<bool>("OpenConnect:Cloud:WorkerTrust:Enabled") &&
            configuration.GetValue<bool>("OpenConnect:Cloud:HostPrivacyTrust:Enabled");
        var trustReady = trustConfigured && !configErrors.Any(e => e.StartsWith("trust:", StringComparison.Ordinal));
        components.Add(new CloudComponentReadiness(
            "trustBindings",
            trustConfigured,
            trustReady,
            trustReady ? "ready" : "misconfigured"));

        var oidcConfigured = configuration.GetValue<bool>("OpenConnect:Cloud:Identity:Enabled") &&
            Uri.TryCreate(configuration["OpenConnect:Cloud:Identity:Authority"], UriKind.Absolute, out var oidcAuthority) &&
            oidcAuthority.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(oidcAuthority.UserInfo) &&
            string.IsNullOrEmpty(oidcAuthority.Query) && string.IsNullOrEmpty(oidcAuthority.Fragment) &&
            !string.IsNullOrWhiteSpace(configuration["OpenConnect:Cloud:Identity:ClientId"]) &&
            !string.IsNullOrWhiteSpace(configuration["OpenConnect:Cloud:Identity:ClientSecret"]);
        if (oidcConfigured)
        {
            var discoveryReady = identityProbe is not null &&
                await identityProbe.IsAvailableAsync(configuration["OpenConnect:Cloud:Identity:Authority"]!, cancellationToken).ConfigureAwait(false);
            components.Add(new CloudComponentReadiness(
                "identityDiscovery", true, discoveryReady,
                identityProbe is null ? "not_verified" : discoveryReady ? "ready" : "unavailable"));
            // Discovery alone cannot prove sign-in or credential validation succeeds.
            components.Add(new CloudComponentReadiness("identityProvider", true, false, "not_verified"));
        }

        var localEnabled = bool.TryParse(configuration["OpenConnect:Cloud:Identity:Local:Enabled"], out var parsedLocalEnabled) &&
            parsedLocalEnabled;
        var localErrors = CloudLocalIdentityConfiguration.Validate(configuration);
        if (localEnabled)
        {
            // A file-sourced bootstrap password is supported but its strength cannot be verified
            // without reading the file, so readiness reports not_verified rather than ready.
            var notVerified = localErrors.Contains(CloudLocalIdentityCodes.BootstrapPasswordNotVerified);
            var blocking = localErrors
                .Where(code => code != CloudLocalIdentityCodes.BootstrapPasswordNotVerified)
                .ToList();
            var localReady = blocking.Count == 0 && !notVerified;
            var localStatus = blocking.Count > 0
                ? blocking[0]
                : notVerified
                    ? "not_verified"
                    : "ready";
            components.Add(new CloudComponentReadiness("localIdentity", true, localReady, localStatus));
        }
        if (!oidcConfigured && !localEnabled)
            components.Add(new CloudComponentReadiness("identityProvider", false, false, "unconfigured"));

        var allReady = components.All(c => c.Ready);
        return new CloudReleaseReadinessReport(
            allReady ? "ready" : "degraded",
            allReady,
            DateTimeOffset.UtcNow,
            components);
    }
}

/// <summary>
/// Validates that Production release configuration has consistent .NET GatewayTrust,
/// WorkerTrust, HostPrivacyTrust, Cloud DB, and Identity settings whenever Node authority
/// or Production Cloud control plane settings are active.
/// </summary>
public static class CloudReleaseConfigurationValidator
{
    public static IReadOnlyList<string> Validate(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var errors = new List<string>();

        var nodeAuthorityConfigured = !string.IsNullOrWhiteSpace(configuration["CLOUD_AUTHORITY_ORIGIN"]);
        var dbConfigured = !string.IsNullOrWhiteSpace(configuration.GetConnectionString("CloudControlPlane"));
        var gwEnabled = configuration.GetValue<bool>("OpenConnect:Cloud:GatewayTrust:Enabled");
        var wkEnabled = configuration.GetValue<bool>("OpenConnect:Cloud:WorkerTrust:Enabled");
        var hpEnabled = configuration.GetValue<bool>("OpenConnect:Cloud:HostPrivacyTrust:Enabled");
        var oidcEnabled = configuration.GetValue<bool>("OpenConnect:Cloud:Identity:Enabled");
        var localEnabled = bool.TryParse(configuration["OpenConnect:Cloud:Identity:Local:Enabled"], out var parsedLocalEnabled) &&
            parsedLocalEnabled;

        if (nodeAuthorityConfigured || gwEnabled || wkEnabled || hpEnabled)
        {
            if (!dbConfigured)
                errors.Add("database: ConnectionStrings:CloudControlPlane is required when cloud authority is active.");
            if (!gwEnabled)
                errors.Add("trust: OpenConnect:Cloud:GatewayTrust:Enabled must be true.");
            if (!wkEnabled)
                errors.Add("trust: OpenConnect:Cloud:WorkerTrust:Enabled must be true.");
            if (!hpEnabled)
                errors.Add("trust: OpenConnect:Cloud:HostPrivacyTrust:Enabled must be true.");

            // At least one provider must be enabled. Every existing OIDC check stays in force
            // whenever OIDC is enabled; local validation runs whenever local auth is enabled.
            if (!oidcEnabled && !localEnabled)
                errors.Add("identity: OpenConnect:Cloud:Identity or OpenConnect:Cloud:Identity:Local must be enabled.");
            if (oidcEnabled)
            {
                var authority = configuration["OpenConnect:Cloud:Identity:Authority"];
                if (!Uri.TryCreate(authority, UriKind.Absolute, out var identityUri) ||
                    identityUri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(identityUri.UserInfo) ||
                    !string.IsNullOrEmpty(identityUri.Query) || !string.IsNullOrEmpty(identityUri.Fragment) ||
                    string.IsNullOrWhiteSpace(configuration["OpenConnect:Cloud:Identity:ClientId"]) ||
                    string.IsNullOrWhiteSpace(configuration["OpenConnect:Cloud:Identity:ClientSecret"]))
                    errors.Add("identity: OpenConnect:Cloud:Identity requires an HTTPS Authority, ClientId, and ClientSecret.");
            }
            if (localEnabled)
                errors.AddRange(CloudLocalIdentityConfiguration.Validate(configuration)
                    .Where(code => code != CloudLocalIdentityCodes.BootstrapPasswordNotVerified)
                    .Select(code => "identity: " + code));

            var gwCerts = configuration.GetSection("OpenConnect:Cloud:GatewayTrust:ClientCertificateSha256").Get<string[]>() ?? [];
            var hpCerts = configuration.GetSection("OpenConnect:Cloud:HostPrivacyTrust:ClientCertificateSha256").Get<string[]>() ?? [];
            CloudWorkerCertificateBinding[] wkBindings;
            try
            { wkBindings = configuration.GetSection("OpenConnect:Cloud:WorkerTrust:Certificates").Get<CloudWorkerCertificateBinding[]>() ?? []; }
            catch (InvalidOperationException)
            {
                wkBindings = [];
                errors.Add("trust: WorkerTrust certificate bindings are invalid.");
            }

            if (gwEnabled && (gwCerts.Length is < 1 or > 16 || gwCerts.Any(pin => !IsValidPin(pin)) ||
                gwCerts.Distinct(StringComparer.OrdinalIgnoreCase).Count() != gwCerts.Length))
                errors.Add("trust: GatewayTrust requires one to sixteen distinct nonzero SHA-256 hex pins.");
            if (hpEnabled && (hpCerts.Length is < 1 or > 16 || hpCerts.Any(pin => !IsValidPin(pin)) ||
                hpCerts.Distinct(StringComparer.OrdinalIgnoreCase).Count() != hpCerts.Length))
                errors.Add("trust: HostPrivacyTrust requires one to sixteen distinct nonzero SHA-256 hex pins.");
            var workerBindingCount = configuration.GetSection("OpenConnect:Cloud:WorkerTrust:Certificates").GetChildren().Count();
            if (wkEnabled && (wkBindings.Length != workerBindingCount || wkBindings.Length is < 1 or > 128 ||
                wkBindings.Any(binding => binding is null || binding.DeploymentId == Guid.Empty || !IsValidPin(binding.ClientCertificateSha256)) ||
                wkBindings.Select(binding => binding?.ClientCertificateSha256).Distinct(StringComparer.OrdinalIgnoreCase).Count() != wkBindings.Length))
                errors.Add("trust: WorkerTrust requires valid deployment IDs and distinct nonzero SHA-256 hex pins.");

            var gwSet = new HashSet<string>(gwCerts.Where(IsValidPin), StringComparer.OrdinalIgnoreCase);
            var wkSet = new HashSet<string>(wkBindings.Where(binding => binding is not null && IsValidPin(binding.ClientCertificateSha256)).Select(binding => binding.ClientCertificateSha256), StringComparer.OrdinalIgnoreCase);
            if (gwSet.Overlaps(wkSet) || hpCerts.Any(pin => IsValidPin(pin) && (gwSet.Contains(pin) || wkSet.Contains(pin))))
                errors.Add("trust: GatewayTrust, WorkerTrust and HostPrivacyTrust certificates must not overlap.");
        }

        return errors;
    }
    private static bool IsValidPin(string? pin) => pin is { Length: 64 } &&
        pin.All(Uri.IsHexDigit) && pin.Any(character => character != '0');
}

public static class CloudDatabaseFailure
{
    public static bool IsDatabaseFailure(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is DbException or TimeoutException)
                return true;
        }
        return false;
    }
}
