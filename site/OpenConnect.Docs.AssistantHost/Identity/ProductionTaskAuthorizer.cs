using OpenConnect.Abstractions;
using OpenConnect.Hosting.AspNetCore.Execution;
using OpenConnect.Privacy;

namespace OpenConnect.Docs.AssistantHost.Identity;

// Revalidate the grant captured at admission, including current authority state.
// A missing or unavailable authority always denies execution.
internal sealed class ProductionTaskAuthorizer(IServiceScopeFactory scopes, TimeProvider clock) : IHostTaskExecutionAuthorizer
{
    public async Task AuthorizeAsync(HostTaskExecution task, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(task);
        cancellationToken.ThrowIfCancellationRequested();
        var binding = task.Authorization;
        if (binding is null || binding.CloudTenantId == Guid.Empty || task.TenantId == default || task.PrincipalId == default ||
            task.SessionId == default || task.TaskId == default || CloudTenantIdentity.ToHostTenantId(binding.CloudTenantId) != task.TenantId ||
            string.IsNullOrWhiteSpace(binding.ApplicationId) || string.IsNullOrWhiteSpace(binding.TokenId) ||
            string.IsNullOrWhiteSpace(binding.Scope) || binding.ExpiresAtUtc <= clock.GetUtcNow())
            throw new UnauthorizedAccessException("Task authorization is unavailable.");

        using var scope = scopes.CreateScope();
        var revocations = scope.ServiceProvider.GetService<IIdentityRevocationStore>();
        var exchange = scope.ServiceProvider.GetService<ProductionIdentityExchange>();
        var authority = scope.ServiceProvider.GetService<IProductionGrantAuthority>();
        if (revocations is not ISharedIdentityRevocationStore || exchange is null || !exchange.UsesRevocationStore(revocations) || authority is null)
            throw new UnauthorizedAccessException("Task authorization is unavailable.");
        var grant = new ScopedIdentityGrant(binding.TokenId, binding.CloudTenantId, task.TenantId, binding.ApplicationId,
            task.PrincipalId, binding.DeviceId, binding.Scope, binding.ExpiresAtUtc);
        if (revocations.IsRevoked(grant.CloudTenantId, grant.ApplicationId, grant.TokenId, grant.DeviceId) ||
            !await authority.IsTaskAuthorizedAsync(grant, task, cancellationToken).ConfigureAwait(false))
            throw new UnauthorizedAccessException("Task authorization is unavailable.");
        cancellationToken.ThrowIfCancellationRequested();
        if (grant.ExpiresAtUtc <= clock.GetUtcNow() ||
            revocations.IsRevoked(grant.CloudTenantId, grant.ApplicationId, grant.TokenId, grant.DeviceId))
            throw new UnauthorizedAccessException("Task authorization is unavailable.");
    }
}
