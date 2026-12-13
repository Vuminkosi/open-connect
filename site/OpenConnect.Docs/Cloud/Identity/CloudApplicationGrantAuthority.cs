using Microsoft.EntityFrameworkCore;
using OpenConnect.Abstractions;

namespace OpenConnect.Docs.Cloud;

public sealed record CloudApplicationGrantCheck(Guid TenantId, Guid ApplicationId, string PrincipalId,
    string TokenId, string Scope, string? DeviceId, long ExpiresAtUnix);

// This checks current membership and the exact issued grant. A signature alone
// cannot authorize a removed member, a different application, or a revoked grant.
public sealed class CloudApplicationGrantAuthority(IDbContextFactory<CloudControlPlaneDbContext> factory, TimeProvider clock)
{
    public async Task<bool> IsReadyAsync(CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        if (!await db.Database.CanConnectAsync(cancellationToken) || !db.Database.GetMigrations().Any() ||
            (await db.Database.GetPendingMigrationsAsync(cancellationToken)).Any())
            return false;
        _ = await db.Applications.AsNoTracking().AnyAsync(cancellationToken);
        _ = await db.Memberships.AsNoTracking().AnyAsync(cancellationToken);
        _ = await db.ApplicationPrincipals.AsNoTracking().AnyAsync(cancellationToken);
        _ = await db.ApplicationGrants.AsNoTracking().AnyAsync(cancellationToken);
        return true;
    }

    public Task<bool> IsAuthorizedAsync(CloudApplicationGrantCheck request, CancellationToken cancellationToken) =>
        CheckAsync(request, false, cancellationToken);

    public Task<bool> IsStepUpAuthorizedAsync(CloudApplicationGrantCheck request, CancellationToken cancellationToken) =>
        CheckAsync(request, true, cancellationToken);

    internal async Task<bool> IsMessagingRecipientAsync(CloudApplicationGrantCheck request, string targetPrincipalId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request is null || request.Scope != "messaging.device" || !CanonicalPrincipal(targetPrincipalId) ||
            !await IsAuthorizedAsync(request, cancellationToken))
            return false;
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var targetExists = await db.ApplicationPrincipals.AsNoTracking().AnyAsync(principal =>
            principal.TenantId == request.TenantId && principal.ApplicationId == request.ApplicationId &&
            principal.PrincipalId == targetPrincipalId && db.Memberships.Any(member =>
                member.TenantId == principal.TenantId && member.SubjectIssuer == principal.SubjectIssuer &&
                member.SubjectId == principal.SubjectId && member.Revision > 0 &&
                (member.Role == "Owner" || member.Role == "Administrator")), cancellationToken);
        return targetExists && await IsAuthorizedAsync(request, cancellationToken);
    }

    private async Task<bool> CheckAsync(CloudApplicationGrantCheck request, bool requireStepUp, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request is null || request.TenantId == Guid.Empty || request.ApplicationId == Guid.Empty ||
            !CanonicalPrincipal(request.PrincipalId) || !Valid(request.TokenId, 256) ||
            !(request.Scope == "docs.assistant" && request.DeviceId is null ||
              !requireStepUp && request.Scope == "messaging.device" && CanonicalPrincipal(request.DeviceId)) ||
            request.ExpiresAtUnix <= clock.GetUtcNow().ToUnixTimeSeconds())
            return false;
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var grantState = await db.ApplicationGrants.AsNoTracking().Where(grant =>
            grant.TenantId == request.TenantId && grant.ApplicationId == request.ApplicationId &&
            grant.TokenId == request.TokenId && grant.PrincipalId == request.PrincipalId && grant.Scope == request.Scope &&
            grant.DeviceId == request.DeviceId && grant.ExpiresAtUnix == request.ExpiresAtUnix && !grant.Revoked && grant.MembershipRevision > 0 &&
            db.Applications.Any(application => application.TenantId == grant.TenantId && application.Id == grant.ApplicationId) &&
            db.ApplicationPrincipals.Any(principal => principal.TenantId == grant.TenantId && principal.ApplicationId == grant.ApplicationId &&
                principal.PrincipalId == grant.PrincipalId && principal.SubjectIssuer == grant.SubjectIssuer && principal.SubjectId == grant.SubjectId) &&
            db.Memberships.Any(member => member.TenantId == grant.TenantId && member.SubjectIssuer == grant.SubjectIssuer &&
                member.SubjectId == grant.SubjectId && member.Revision == grant.MembershipRevision &&
                (member.Role == "Owner" || member.Role == "Administrator")))
            .Select(grant => new { grant.StrongAuthenticatedAtUnix }).SingleOrDefaultAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        return grantState is not null && request.ExpiresAtUnix > now &&
            (!requireStepUp || grantState.StrongAuthenticatedAtUnix is { } at && at >= now - 300 && at <= now + 30);
    }

    private static bool Valid(string? value, int limit) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= limit && value.All(character => !char.IsControl(character));

    private static bool CanonicalPrincipal(string? value)
    {
        if (value is null || value.Length != 26)
            return false;
        try
        { var parsed = Ulid.Parse(value); return parsed != default && parsed.ToString() == value; }
        catch (FormatException) { return false; }
    }
}
