using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenConnect.Abstractions.Documents;

namespace OpenConnect.Persistence.EFCore.Documents;

/// <summary>DI extensions registering EF Core durable document persistence.</summary>
public static class DocumentPersistenceServiceCollectionExtensions
{
    public static IServiceCollection AddOpenConnectDocumentPersistence<TContext>(this IServiceCollection services)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddScoped<IDocumentServiceStore, EfDocumentServiceStore<TContext>>();
        return services;
    }
}
