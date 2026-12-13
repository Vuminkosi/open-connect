using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using OpenConnect.Abstractions;
using OpenConnect.Docs.AssistantHost.Identity;
using OpenConnect.Hosting.AspNetCore.Execution;
using OpenConnect.Privacy;
using Xunit;

namespace OpenConnect.Docs.AssistantHost.Tests;

public sealed class ProductionTaskAuthorizerTests
{
    [Fact]
    public async Task RechecksTheBoundGrantAndDeniesRevocationDuringAuthorityCheck()
    {
        var revocations = new Revocations();
        var authority = new Authority();
        var clock = new Clock();
        using var services = CreateServices(revocations, authority, clock);
        var authorizer = new ProductionTaskAuthorizer(services.GetRequiredService<IServiceScopeFactory>(), clock);
        var task = CreateTask(clock.Now);

        await authorizer.AuthorizeAsync(task, default);
        Assert.Equal(task.TaskId, authority.LastTask!.TaskId);
        Assert.Equal(task.Authorization!.ApplicationId, authority.LastGrant!.ApplicationId);
        authority.Allowed = false;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => authorizer.AuthorizeAsync(task, default));
        authority.Allowed = true;
        authority.OnCheck = () => revocations.Revoked = true;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => authorizer.AuthorizeAsync(task, default));
        revocations.Revoked = false;
        authority.OnCheck = () => clock.Now = clock.Now.AddMinutes(2);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => authorizer.AuthorizeAsync(task, default));
    }

    [Fact]
    public async Task MissingAuthorityOrMismatchedTenantFailsClosed()
    {
        var clock = new Clock();
        var revocations = new Revocations();
        using var services = CreateServices(revocations, null, clock);
        var authorizer = new ProductionTaskAuthorizer(services.GetRequiredService<IServiceScopeFactory>(), clock);
        var task = CreateTask(clock.Now);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => authorizer.AuthorizeAsync(task, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => authorizer.AuthorizeAsync(task with { Authorization = null }, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => authorizer.AuthorizeAsync(task with { TenantId = new TenantId(Ulid.NewUlid()) }, default));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => authorizer.AuthorizeAsync(task, canceled.Token));
    }

    private static ServiceProvider CreateServices(Revocations revocations, Authority? authority, TimeProvider clock)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IIdentityRevocationStore>(revocations);
        services.AddSingleton(new ProductionIdentityExchange("a-unique-signing-key-at-least-32-bytes", revocations, clock));
        if (authority is not null)
            services.AddSingleton<IProductionGrantAuthority>(authority);
        return services.BuildServiceProvider();
    }

    private static HostTaskExecution CreateTask(DateTimeOffset now)
    {
        var cloudTenant = Guid.NewGuid();
        return new HostTaskExecution(new TaskId(Ulid.NewUlid()), CloudTenantIdentity.ToHostTenantId(cloudTenant),
            new PrincipalId(Ulid.NewUlid()), new SessionId(Ulid.NewUlid()), "message", "key")
        { Authorization = new HostTaskAuthorization(cloudTenant, "app", "token", "device", "docs.assistant", now.AddMinutes(1)) };
    }

    private sealed class Revocations : ISharedIdentityRevocationStore
    {
        public bool Revoked { get; set; }
        public bool IsRevoked(Guid tenantId, string applicationId, string tokenId, string? deviceId) => Revoked;
        public void RevokeToken(Guid tenantId, string applicationId, string tokenId) => Revoked = true;
        public void RevokeDevice(Guid tenantId, string applicationId, string deviceId) => Revoked = true;
    }

    private sealed class Authority : IProductionGrantAuthority
    {
        public ValueTask<bool> IsReadyAsync(CancellationToken cancellationToken) => ValueTask.FromResult(true);
        public bool Allowed { get; set; } = true;
        public Action? OnCheck { get; set; }
        public ScopedIdentityGrant? LastGrant { get; private set; }
        public HostTaskExecution? LastTask { get; private set; }
        public ValueTask<bool> IsAuthorizedAsync(ScopedIdentityGrant grant, HttpContext context, CancellationToken cancellationToken) => ValueTask.FromResult(false);
        public ValueTask<bool> IsTaskAuthorizedAsync(ScopedIdentityGrant grant, HostTaskExecution task, CancellationToken cancellationToken)
        {
            LastGrant = grant;
            LastTask = task;
            OnCheck?.Invoke();
            return ValueTask.FromResult(Allowed);
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
