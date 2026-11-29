using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using OpenConnect.Persistence.EFCore.Context;

namespace OpenConnect.Docs.AssistantHost;

internal sealed class ApplicationDesignTimeFactory : IDesignTimeDbContextFactory<OpenConnectDbContext>
{
    public OpenConnectDbContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Default");
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException("Set ConnectionStrings__Default before running application EF commands.");

        var options = new DbContextOptionsBuilder<OpenConnectDbContext>()
            .UseNpgsql(connectionString, npgsql => npgsql.MigrationsAssembly(typeof(ApplicationDesignTimeFactory).Assembly.FullName))
            .Options;
        return new OpenConnectDbContext(options);
    }
}
