using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenConnect.Abstractions;
using OpenConnect.Navigator.Operational.Durable;

namespace OpenConnect.Navigator.AspNetCore;

public static class NavigatorServiceCollectionExtensions
{
    public static IServiceCollection AddOpenConnectNavigator(this IServiceCollection services, Action<NavigatorOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (!services.Any(d => d.ServiceType == typeof(IAgentDefinitionRegistry)))
            throw new InvalidOperationException("Register OpenConnect with AddOpenConnect() before AddOpenConnectNavigator().");

        services.TryAddSingleton<IValidateOptions<NavigatorOptions>, NavigatorOptionsValidator>();
        services.AddOptions<NavigatorOptions>().Configure(options => configure?.Invoke(options)).ValidateOnStart();
        services.TryAddSingleton<NavigatorTargetRegistry>();
        services.TryAddSingleton<NavigatorTourValidator>();
        services.TryAddSingleton<NavigatorMemoryStore>(provider =>
        {
            var options = provider.GetService<IOptions<NavigatorOptions>>()?.Value;
            var timeProvider = provider.GetService<TimeProvider>() ?? TimeProvider.System;
            return new NavigatorMemoryStore(timeProvider, options?.SessionTtl);
        });
        services.TryAddSingleton<INavigatorSessionStore>(provider => provider.GetRequiredService<NavigatorMemoryStore>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, NavigatorStoreDurabilityStartupCheck>());
        return services;
    }

    /// <summary>Replaces the default in-memory session store with <see cref="DurableNavigatorSessionStore"/> backed by <see cref="IDurableNavigatorStore"/>.</summary>
    public static IServiceCollection AddDurableNavigatorSessionStore(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.Replace(ServiceDescriptor.Singleton<INavigatorSessionStore>(provider =>
        {
            var durable = provider.GetRequiredService<IDurableNavigatorStore>();
            var options = provider.GetService<IOptions<NavigatorOptions>>()?.Value;
            var timeProvider = provider.GetService<TimeProvider>() ?? TimeProvider.System;
            return new DurableNavigatorSessionStore(durable, timeProvider, options?.SessionTtl);
        }));
        return services;
    }
}

internal sealed class NavigatorStoreDurabilityStartupCheck(
    INavigatorSessionStore store,
    IOptions<NavigatorOptions> options,
    ILogger<NavigatorStoreDurabilityStartupCheck> logger,
    IHostEnvironment? environment = null) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (store.IsDurable)
            return Task.CompletedTask;

        var isDevelopment = environment is null || environment.IsDevelopment();
        if (isDevelopment)
            return Task.CompletedTask;

        if (options.Value.RequireDurableStore)
            throw new InvalidOperationException(
                "OpenConnect Navigator is configured with RequireDurableStore = true, but the registered INavigatorSessionStore is not durable (IsDurable == false). Register a durable store such as AddDurableNavigatorSessionStore().");

        logger.LogWarning(
            "OpenConnect Navigator is running in environment '{EnvironmentName}' with a non-durable INavigatorSessionStore (IsDurable == false). Sessions, approvals, receipts, and events will not survive restarts or be shared across replicas.",
            environment!.EnvironmentName);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
