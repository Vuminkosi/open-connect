using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenConnect.Docs.AssistantHost.Identity;
using OpenConnect.Persistence.EFCore.Context;
using Xunit;

namespace OpenConnect.Docs.AssistantHost.Tests;

public sealed class EfIdentityRevocationStoreTests
{
    [Fact]
    public void RevocationsPersistAcrossStoresAndAreTenantAndApplicationScoped()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var provider = new ServiceCollection()
            .AddDbContext<OpenConnectDbContext>(options => options.UseSqlite(connection))
            .BuildServiceProvider();
        using (var scope = provider.CreateScope())
            scope.ServiceProvider.GetRequiredService<OpenConnectDbContext>().Database.EnsureCreated();
        var first = new EfIdentityRevocationStore(provider.GetRequiredService<IServiceScopeFactory>());
        var second = new EfIdentityRevocationStore(provider.GetRequiredService<IServiceScopeFactory>());
        var tenant = Guid.NewGuid();
        var otherTenant = Guid.NewGuid();
        first.RevokeToken(tenant, "app-a", "token");
        first.RevokeToken(tenant, "app-a", "token");
        first.RevokeDevice(tenant, "app-b", "device");
        Assert.True(second.IsRevoked(tenant, "app-a", "token", null));
        Assert.False(second.IsRevoked(otherTenant, "app-a", "token", null));
        Assert.False(second.IsRevoked(tenant, "app-b", "token", null));
        Assert.True(second.IsRevoked(tenant, "app-b", "another-token", "device"));
        Assert.False(second.IsRevoked(otherTenant, "app-b", "another-token", "device"));
        Assert.Throws<ArgumentException>(() => second.RevokeToken(Guid.Empty, "app", "token"));
    }

    [Fact]
    public void MissingDatabaseFailsClosed()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var provider = new ServiceCollection()
            .AddDbContext<OpenConnectDbContext>(options => options.UseSqlite(connection))
            .BuildServiceProvider();
        var store = new EfIdentityRevocationStore(provider.GetRequiredService<IServiceScopeFactory>());
        Assert.Throws<SqliteException>(() => store.IsRevoked(Guid.NewGuid(), "app", "token", null));
    }
}
