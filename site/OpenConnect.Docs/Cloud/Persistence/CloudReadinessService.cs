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

public sealed class CloudReadinessService(IDbContextFactory<CloudControlPlaneDbContext> contextFactory)
{
    public async Task<bool> IsReadyAsync(CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await db.Database.CanConnectAsync(cancellationToken) &&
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
            !string.IsNullOrWhiteSpace(configuration["OpenConnect:Cloud:Identity:Authority"]);
        components.Add(new CloudComponentReadiness(
            "identityProvider",
            oidcConfigured,
            oidcConfigured,
            oidcConfigured ? "ready" : "unconfigured"));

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
            if (!oidcEnabled || string.IsNullOrWhiteSpace(configuration["OpenConnect:Cloud:Identity:Authority"]))
                errors.Add("identity: OpenConnect:Cloud:Identity must be enabled with an Authority.");

            var gwCerts = configuration.GetSection("OpenConnect:Cloud:GatewayTrust:ClientCertificateSha256").Get<string[]>() ?? [];
            var hpCerts = configuration.GetSection("OpenConnect:Cloud:HostPrivacyTrust:ClientCertificateSha256").Get<string[]>() ?? [];
            var wkBindings = configuration.GetSection("OpenConnect:Cloud:WorkerTrust:Certificates").Get<CloudWorkerCertificateBinding[]>() ?? [];

            if (gwEnabled && gwCerts.All(string.IsNullOrWhiteSpace))
                errors.Add("trust: GatewayTrust requires at least one client certificate SHA-256.");
            if (hpEnabled && hpCerts.All(string.IsNullOrWhiteSpace))
                errors.Add("trust: HostPrivacyTrust requires at least one client certificate SHA-256.");
            if (wkEnabled && wkBindings.Length == 0)
                errors.Add("trust: WorkerTrust requires at least one deployment certificate binding.");

            var gwSet = new HashSet<string>(gwCerts.Where(s => !string.IsNullOrWhiteSpace(s)), StringComparer.OrdinalIgnoreCase);
            var wkSet = new HashSet<string>(wkBindings.Select(b => b.ClientCertificateSha256).Where(s => !string.IsNullOrWhiteSpace(s)), StringComparer.OrdinalIgnoreCase);
            if (hpCerts.Any(c => !string.IsNullOrWhiteSpace(c) && (gwSet.Contains(c) || wkSet.Contains(c))))
                errors.Add("trust: HostPrivacyTrust certificates must not overlap with GatewayTrust or WorkerTrust.");
        }

        return errors;
    }
}

public static class CloudDatabaseFailure
{
    public static bool IsDatabaseFailure(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is DbException or TimeoutException) return true;
        }
        return false;
    }
}
