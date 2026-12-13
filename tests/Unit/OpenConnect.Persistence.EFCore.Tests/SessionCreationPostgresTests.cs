using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Persistence;
using OpenConnect.Persistence.EFCore.Context;
using OpenConnect.Persistence.EFCore.DependencyInjection;
using Xunit;

namespace OpenConnect.Persistence.EFCore.Tests;

public sealed class SessionCreationPostgresTests
{
    [DeviceRevocationPostgresFact]
    public async Task SessionAndMappingCommitOrRollBackTogether()
    {
        var connection = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_DEVICE_POSTGRES")!;
        var services = new ServiceCollection();
        services.AddDbContext<OpenConnectDbContext>(options => options.UseNpgsql(connection));
        services.AddOpenConnectEntityFramework<OpenConnectDbContext>();
        await using var provider = services.BuildServiceProvider();
        await using (var setup = provider.CreateAsyncScope())
            await setup.ServiceProvider.GetRequiredService<OpenConnectDbContext>().Database.EnsureCreatedAsync();

        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var rejectedSession = new SessionId(Ulid.NewUlid());
        var rejectedPublic = Guid.NewGuid();
        await using (var attempt = provider.CreateAsyncScope())
        {
            var store = attempt.ServiceProvider.GetRequiredService<ISessionStore>();
            var mapping = attempt.ServiceProvider.GetRequiredService<ISessionUuidMappingStore>();
            var uow = attempt.ServiceProvider.GetRequiredService<IOpenConnectPersistenceUnitOfWork>();
            await Assert.ThrowsAsync<InvalidOperationException>(() => uow.ExecuteAsync<int>(async ct =>
            {
                Assert.Equal(SessionUuidMappingSaveOutcome.Saved, await mapping.TryAddAsync(rejectedPublic, rejectedSession, tenant, principal, ct));
                await store.UpsertAsync(new(rejectedSession, tenant, principal, 1), ct);
                throw new InvalidOperationException("rollback test");
            }));
        }
        var session = new SessionId(Ulid.NewUlid());
        var publicId = Guid.NewGuid();
        await using (var attempt = provider.CreateAsyncScope())
        {
            var store = attempt.ServiceProvider.GetRequiredService<ISessionStore>();
            var mapping = attempt.ServiceProvider.GetRequiredService<ISessionUuidMappingStore>();
            var uow = attempt.ServiceProvider.GetRequiredService<IOpenConnectPersistenceUnitOfWork>();
            Assert.Null(await store.GetAsync(rejectedSession, tenant, principal));
            Assert.Null(await mapping.ResolveAsync(rejectedPublic, tenant, principal));
            Assert.Equal(SessionUuidMappingSaveOutcome.Saved, await uow.ExecuteAsync(async ct =>
            {
                var result = await mapping.TryAddAsync(publicId, session, tenant, principal, ct);
                await store.UpsertAsync(new(session, tenant, principal, 1), ct);
                return result;
            }));
        }
        await using var verify = provider.CreateAsyncScope();
        var verifiedStore = verify.ServiceProvider.GetRequiredService<ISessionStore>();
        var verifiedMapping = verify.ServiceProvider.GetRequiredService<ISessionUuidMappingStore>();
        Assert.Equal(session, (await verifiedStore.GetAsync(session, tenant, principal))!.Id);
        Assert.Equal(session, await verifiedMapping.ResolveAsync(publicId, tenant, principal));
        Assert.Null(await verifiedStore.GetAsync(session, new TenantId(Ulid.NewUlid()), principal));
        Assert.Null(await verifiedMapping.ResolveAsync(publicId, tenant, new PrincipalId(Ulid.NewUlid())));
    }

    [DeviceRevocationPostgresFact]
    public async Task ConflictingTaskIdentityRollsBackNewSession()
    {
        var connection = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_DEVICE_POSTGRES")!;
        var services = new ServiceCollection();
        services.AddDbContext<OpenConnectDbContext>(options => options.UseNpgsql(connection));
        services.AddOpenConnectEntityFramework<OpenConnectDbContext>();
        await using var provider = services.BuildServiceProvider();
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var original = new TaskId(Ulid.NewUlid());
        var attempted = new TaskId(Ulid.NewUlid());
        var session = new SessionId(Ulid.NewUlid());
        var key = Guid.NewGuid().ToString("N");
        await using (var setup = provider.CreateAsyncScope())
        {
            await setup.ServiceProvider.GetRequiredService<OpenConnectDbContext>().Database.EnsureCreatedAsync();
            await setup.ServiceProvider.GetRequiredService<ITaskStore>().AcceptAsync(new(original, tenant, principal, key));
        }
        await using (var attempt = provider.CreateAsyncScope())
        {
            var sessions = attempt.ServiceProvider.GetRequiredService<ISessionStore>();
            var tasks = attempt.ServiceProvider.GetRequiredService<ITaskStore>();
            var uow = attempt.ServiceProvider.GetRequiredService<IOpenConnectPersistenceUnitOfWork>();
            await Assert.ThrowsAsync<InvalidOperationException>(() => uow.ExecuteAsync(async ct =>
            {
                await sessions.UpsertAsync(new(session, tenant, principal, 1), ct);
                var accepted = await tasks.AcceptAsync(new(attempted, tenant, principal, key), ct);
                if (accepted.Id != attempted)
                    throw new InvalidOperationException("conflicting task identity");
                return true;
            }));
        }
        await using var verify = provider.CreateAsyncScope();
        Assert.Null(await verify.ServiceProvider.GetRequiredService<ISessionStore>().GetAsync(session, tenant, principal));
        Assert.NotNull(await verify.ServiceProvider.GetRequiredService<ITaskStore>().GetAsync(original));
        Assert.Null(await verify.ServiceProvider.GetRequiredService<ITaskStore>().GetAsync(attempted));
    }
}
