using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenConnect.Abstractions;

namespace OpenConnect.QdrantVactor;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddQdrantVactor(this IServiceCollection services, Action<QdrantVactorOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        services.AddSingleton<IValidateOptions<QdrantVactorOptions>, QdrantVactorOptionsValidator>();
        services.AddOptions<QdrantVactorOptions>().Configure(configure).ValidateOnStart();
        services.TryAddSingleton<IEmbeddingGenerator, DeterministicEmbeddingStub>();
        services.TryAddSingleton<IVectorStore, InMemoryVectorStore>();
        services.TryAddSingleton<IProjectionReader, ProjectionReader>();
        services.TryAddSingleton<IAgentScopeAuthorizer, DenyAgentScopeAuthorizer>();
        services.AddLogging();
        services.TryAddSingleton(provider => new QdrantVactorIndexer(
            provider.GetRequiredService<IProjectionReader>(), provider.GetRequiredService<IEmbeddingGenerator>(),
            provider.GetRequiredService<IVectorStore>(), provider.GetRequiredService<IOptions<QdrantVactorOptions>>(),
            provider.GetService<IAgentEventSubscriptionV2>())
        { Logger = provider.GetService<ILogger<QdrantVactorIndexer>>() });
        services.TryAddSingleton<OpenConnect.Abstractions.IAgentSemanticMemory>(provider => new SemanticMemorySearchProvider(
            provider.GetRequiredService<IEmbeddingGenerator>(),
            provider.GetRequiredService<IVectorStore>(),
            provider.GetRequiredService<IAgentScopeAuthorizer>())
        {
            Options = provider.GetService<IOptions<QdrantVactorOptions>>()
        });
        services.TryAddEnumerable(ServiceDescriptor.Singleton<Microsoft.Extensions.Hosting.IHostedService, QdrantVactorService>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<QdrantVactorOptions>, SubscriptionOptionsValidator>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<QdrantVactorOptions>, ProjectionOptionsValidator>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<QdrantVactorOptions>, EmbeddingGeneratorOptionsValidator>());
        return services;
    }

    /// <summary>
    /// Replaces the in-memory store with the Qdrant REST store. Requires an API key, a valid endpoint,
    /// and a custom <see cref="IEmbeddingGenerator"/> unless <see cref="QdrantVactorOptions.AllowDeterministicEmbeddingStubWithRestStore"/>
    /// is explicitly enabled for non-production development or testing.
    /// </summary>
    public static IServiceCollection UseQdrantRestVectorStore(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<QdrantRestStoreMarker>();
        services.Replace(ServiceDescriptor.Singleton<IVectorStore>(provider =>
        {
            var options = provider.GetRequiredService<IOptions<QdrantVactorOptions>>().Value;
            if (options.Endpoint is null || string.IsNullOrWhiteSpace(options.ApiKey))
                throw new InvalidOperationException("Qdrant REST store requires Endpoint and ApiKey.");
            // Singleton store owns one long-lived client (avoids a new package dependency).
            return new QdrantVectorStoreRest(new HttpClient { Timeout = TimeSpan.FromSeconds(30) }, options.Endpoint, options.ApiKey, options.CollectionName, options.VectorSize);
        }));
        return services;
    }

    private sealed class QdrantRestStoreMarker;

    private sealed class SubscriptionOptionsValidator(IServiceProvider services) : IValidateOptions<QdrantVactorOptions>
    {
        public ValidateOptionsResult Validate(string? name, QdrantVactorOptions options) =>
            options.Enabled && options.SubscribeToAgentEvents && services.GetService<OpenConnect.Abstractions.IAgentEventSubscriptionV2>() is null
                ? ValidateOptionsResult.Fail("QdrantVactor requires IAgentEventSubscriptionV2 when enabled for agent event subscriptions.")
                : ValidateOptionsResult.Success;
    }

    private sealed class ProjectionOptionsValidator(IServiceProvider services) : IValidateOptions<QdrantVactorOptions>
    {
        public ValidateOptionsResult Validate(string? name, QdrantVactorOptions options) =>
            options.Enabled && options.SubscribeToAgentEvents && (services.GetService<IProjectionReader>() is null or ProjectionReader)
                ? ValidateOptionsResult.Fail("QdrantVactor requires a custom IProjectionReader when enabled for agent event subscriptions.")
                : ValidateOptionsResult.Success;
    }

    private sealed class EmbeddingGeneratorOptionsValidator(IServiceProvider services) : IValidateOptions<QdrantVactorOptions>
    {
        public ValidateOptionsResult Validate(string? name, QdrantVactorOptions options) =>
            options.Enabled &&
            !options.AllowDeterministicEmbeddingStubWithRestStore &&
            services.GetService<QdrantRestStoreMarker>() is not null &&
            services.GetService<IEmbeddingGenerator>() is null or DeterministicEmbeddingStub
                ? ValidateOptionsResult.Fail("QdrantVactor requires a custom IEmbeddingGenerator when using the Qdrant REST vector store. Register an IEmbeddingGenerator matching VectorSize, or set AllowDeterministicEmbeddingStubWithRestStore = true for non-production development/testing.")
                : ValidateOptionsResult.Success;
    }
}
