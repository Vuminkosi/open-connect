using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using OpenConnect.Abstractions.Persistence;
using OpenConnect.Persistence.EFCore.Configuration;
using OpenConnect.Persistence.EFCore.Outbox;
using OpenConnect.Persistence.EFCore.Stores;
using OpenConnect.Persistence.EFCore.Transactions;

namespace OpenConnect.Persistence.EFCore.DependencyInjection;

public static class OpenConnectEfServiceCollectionExtensions
{
    private sealed record EfContextRegistrationMarker(Type ContextType);

    public static IServiceCollection AddOpenConnectEntityFramework<TContext>(this IServiceCollection services, Action<OpenConnectEfOptions>? configure = null) where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        var existingMarker = services
            .FirstOrDefault(d => d.ServiceType == typeof(EfContextRegistrationMarker))?
            .ImplementationInstance as EfContextRegistrationMarker;
        if (existingMarker is not null && existingMarker.ContextType != typeof(TContext))
            throw new InvalidOperationException("ef_ambiguous_registration: only one OpenConnect EF context may be registered.");
        if (!services.Any(d => d.ServiceType == typeof(TContext)))
            throw new InvalidOperationException($"{OpenConnect.Abstractions.ErrorCodes.EfContextMissing}: Register ApplicationDbContext before AddOpenConnectEntityFramework.");
        if (existingMarker is null)
            services.AddSingleton(new EfContextRegistrationMarker(typeof(TContext)));

        // TryAdd* keeps repeats on the same collection safe. This static set only rejects a
        // second, different context because named stores are not supported.
        services.AddSingleton<IValidateOptions<OpenConnectEfOptions>, OpenConnectEfOptionsValidator>();
        services.AddOptions<OpenConnectEfOptions>().Configure(configure ?? (_ => { })).ValidateOnStart();
        services.TryAddScoped<EfTaskStore<TContext>>();
        services.TryAddScoped<OpenConnect.Abstractions.ITaskStore>(provider => provider.GetRequiredService<EfTaskStore<TContext>>());
        // Replace any singleton in-memory fallback registered before EF so durable EF lifecycle store wins.
        var existingLifecycle = services.FirstOrDefault(d => d.ServiceType == typeof(ITaskLifecycleStore));
        if (existingLifecycle is { Lifetime: ServiceLifetime.Singleton })
            services.Remove(existingLifecycle);
        services.TryAddScoped<ITaskLifecycleStore>(provider => provider.GetRequiredService<EfTaskStore<TContext>>());
        services.TryAddScoped<OpenConnect.Abstractions.IEventJournal, EfEventJournal<TContext>>();
        services.TryAddScoped<OpenConnect.Abstractions.IOutboxStore, EfOutboxStore<TContext>>();
        // A persistence-only host can write outbox rows without running a dispatch worker.
        // Resolving the dispatcher still requires a publisher before any rows can be claimed.
        services.TryAddScoped<IClaimedOutboxDispatcher>(provider => new ClaimedOutboxDispatcher<TContext>(
            provider.GetRequiredService<TContext>(),
            provider.GetRequiredService<IOptions<OpenConnectEfOptions>>(),
            provider.GetRequiredService<ICommittedOutboxPublisher>()));
        services.TryAddScoped<ISessionStore, EfSessionStore<TContext>>();
        services.TryAddScoped<ILeaseStore, EfLeaseStore<TContext>>();
        services.TryAddScoped<IApprovalStore, EfApprovalStore<TContext>>();
        services.TryAddScoped<IPrivacyTokenVault, EfPrivacyTokenVault<TContext>>();
        services.TryAddScoped<INativeAgentSessionStore, EfNativeAgentSessionStore<TContext>>();
        services.TryAddScoped<ISessionUuidMappingStore, EfSessionUuidMappingStore<TContext>>();
        services.TryAddScoped<IDurableSessionUuidResolver, EfSessionUuidResolver<TContext>>();
        services.TryAddScoped<IOpenConnectPersistenceUnitOfWork, EfUnitOfWork<TContext>>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, Health.EfStartupValidator<TContext>>());
        return services;
    }

    /// <summary>
    /// Registers the opt-in hosted service that periodically purges expired privacy token rows
    /// (<c>ExpiresUtc &lt;= nowUtc</c>) from <typeparamref name="TContext"/> in bounded batches.
    /// </summary>
    public static IServiceCollection AddOpenConnectPrivacyTokenPurge<TContext>(
        this IServiceCollection services,
        Action<PrivacyTokenPurgeOptions>? configure = null) where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<PrivacyTokenPurgeOptions>, PrivacyTokenPurgeOptionsValidator>());
        services.AddOptions<PrivacyTokenPurgeOptions>().Configure(configure ?? (_ => { })).ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, EfPrivacyTokenPurgeService<TContext>>());
        services.TryAddSingleton(sp => sp.GetServices<IHostedService>().OfType<EfPrivacyTokenPurgeService<TContext>>().First());
        return services;
    }
}
