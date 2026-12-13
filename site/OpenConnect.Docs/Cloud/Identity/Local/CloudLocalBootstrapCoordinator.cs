using System.Security.Cryptography;

namespace OpenConnect.Docs.Cloud;

public sealed record CloudLocalBootstrapOutcome(bool Applied, IReadOnlyList<string> Audits);

/// <summary>
/// Idempotent bootstrap reconciliation. Reads current state, decides the minimal change set,
/// then applies it in one transaction. Repeated restarts with unchanged configuration produce
/// no writes and no audit rows.
/// </summary>
public sealed class CloudLocalBootstrapCoordinator(
    ICloudLocalAccountStore store,
    ICloudLocalPasswordHasher hasher,
    CloudLocalIdentityOptions options,
    ILogger<CloudLocalBootstrapCoordinator> logger)
{
    private const string OwnerRole = "Owner";

    public async Task<CloudLocalBootstrapOutcome?> ReconcileAsync(CancellationToken cancellationToken)
    {
        if (!options.Enabled || !options.BootstrapEnabled)
            return null;
        if (string.IsNullOrEmpty(options.BootstrapEmail) || string.IsNullOrEmpty(options.BootstrapPassword) ||
            string.IsNullOrEmpty(options.BootstrapOrganizationName) || string.IsNullOrEmpty(options.Issuer))
            throw new CloudLocalIdentityConfigurationException(CloudLocalIdentityCodes.BootstrapPasswordMissing);

        var tenantId = CloudLocalTenantId.Compute(options.Issuer);
        var state = await store.LoadBootstrapStateAsync(tenantId, cancellationToken);
        var isNewAccount = state.Account is null;
        var accountId = state.Account?.Id ?? Guid.NewGuid();
        var email = CloudLocalEmail.Normalize(options.BootstrapEmail);
        var display = CloudLocalEmail.Display(options.BootstrapEmail);
        var subjectId = CloudLocalEmail.ToSubjectId(accountId);
        var subjectHash = CloudIdentityFingerprint.Compute(new CloudSubject(options.Issuer, subjectId));
        var membership = await store.FindMembershipAsync(
            tenantId, options.Issuer, subjectId, subjectHash, cancellationToken);
        var firstRun = isNewAccount && !state.TenantExists && membership is null;

        var audits = new List<string>();
        string? passwordHash = null;
        var rotateStamp = false;
        var clearLockout = false;
        var emailChanged = false;
        var planEmail = email;
        var planDisplay = display;

        if (isNewAccount)
        {
            // Operational invariant while BootstrapEnabled=true: a missing bootstrap account is
            // re-created on every restart. Emit a distinct action so a deleted account is visible
            // to operators instead of looking like a first-time provision.
            passwordHash = hasher.Hash(options.BootstrapPassword);
            rotateStamp = true;
            audits.Add(firstRun ? "local_admin.provisioned" : "local_admin.reprovisioned");
        }
        else if (options.SyncCredentials)
        {
            var existing = state.Account!;
            emailChanged = !string.Equals(existing.EmailNormalized, email, StringComparison.Ordinal);
            var passwordChanged = false;
            if (!hasher.Verify(existing.PasswordHash, options.BootstrapPassword))
            {
                passwordHash = hasher.Hash(options.BootstrapPassword);
                passwordChanged = true;
                audits.Add("credentials_updated");
            }
            else if (hasher.NeedsRehash(existing.PasswordHash))
            {
                // Same credential under a stronger parameter set: upgrade the hash in place.
                // The password did not change, so the security stamp (and existing sessions)
                // must not be rotated.
                passwordHash = hasher.Hash(options.BootstrapPassword);
                audits.Add("local_admin.hash_upgraded");
            }
            if (emailChanged)
                audits.Add("email_updated");
            rotateStamp = passwordChanged || emailChanged;
            clearLockout = rotateStamp;
        }
        else
        {
            // SyncCredentials is disabled: keep the existing credential and display e-mail exactly
            // as stored, but still reconcile the organization and owner membership below.
            planEmail = state.Account!.EmailNormalized;
            planDisplay = state.Account!.EmailDisplay;
        }

        if (!state.TenantExists)
            audits.Add("tenant.created");

        var revision = Math.Max(1, Math.Max(membership?.Revision ?? 0, membership?.LastRevision ?? 0));
        var createMembership = membership is null;
        var updateMembership = membership is not null &&
            (membership.Role != OwnerRole || membership.Revision != revision);

        // Operational invariant while BootstrapEnabled=true: a demoted or deleted owner membership
        // is restored on the next reconciliation. Emit a distinct action so operators can observe it.
        if ((membership is { Role: not OwnerRole }) || (membership is null && !firstRun))
            audits.Add("local_admin.membership_restored");
        var securityStamp = rotateStamp || state.Account is null
            ? NewSecurityStamp()
            : state.Account.SecurityStamp;

        var plan = new CloudLocalBootstrapPlan(
            tenantId,
            accountId,
            isNewAccount,
            planEmail,
            planDisplay,
            passwordHash,
            securityStamp,
            rotateStamp,
            clearLockout,
            options.BootstrapOrganizationName.Trim(),
            !state.TenantExists,
            options.Issuer,
            subjectId,
            subjectHash,
            revision,
            createMembership,
            updateMembership,
            audits);

        await store.ApplyBootstrapAsync(plan, cancellationToken);
        logger.LogInformation("Local bootstrap reconciliation completed with {AuditCount} change(s).", audits.Count);
        return new CloudLocalBootstrapOutcome(audits.Count > 0, audits);
    }

    private static string NewSecurityStamp() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
}

/// <summary>Runs bootstrap reconciliation once at startup before the host begins serving requests.</summary>
public static class CloudLocalBootstrapHost
{
    public static async Task RunAsync(IServiceProvider services, CloudLocalIdentityOptions options,
        ILogger logger, CancellationToken cancellationToken)
    {
        if (!options.Enabled || !options.BootstrapEnabled)
            return;
        await using var scope = services.CreateAsyncScope();
        var hasher = scope.ServiceProvider.GetRequiredService<ICloudLocalPasswordHasher>();
        hasher.Warmup();
        var coordinator = scope.ServiceProvider.GetRequiredService<CloudLocalBootstrapCoordinator>();
        await coordinator.ReconcileAsync(cancellationToken);

        // Config-gated capability entitlement seed. It runs only after the bootstrap organization
        // and account are provisioned above, and only when OpenConnect:Cloud:Bootstrap:EntitleAllCapabilities
        // is enabled. The seed is intentionally outside the credential bootstrap transaction.
        var seed = scope.ServiceProvider.GetRequiredService<CloudLocalCapabilityBootstrap>();
        await seed.ReconcileAsync(CloudLocalTenantId.Compute(options.Issuer), cancellationToken);

        logger.LogInformation("Local identity bootstrap finished.");
    }
}
