using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenConnect.Abstractions;
using OpenConnect.QdrantVactor;
using Xunit;

namespace OpenConnect.QdrantVactor.Tests;

public sealed class RestRegistrationTests
{
    [Fact]
    public void UseQdrantRestVectorStoreRejectsDeterministicStubByDefault()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddQdrantVactor(o =>
        {
            o.Enabled = true;
            o.SubscribeToAgentEvents = false;
            o.Endpoint = new Uri("http://qdrant.test:6333");
            o.ApiKey = "test-key";
        });
        services.UseQdrantRestVectorStore();
        using var provider = services.BuildServiceProvider();

        var error = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IVectorStore>());
        Assert.Contains("IEmbeddingGenerator", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UseQdrantRestVectorStoreAllowsStubWhenExplicitlyOptedIn()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddQdrantVactor(o =>
        {
            o.Enabled = true;
            o.SubscribeToAgentEvents = false;
            o.Endpoint = new Uri("http://qdrant.test:6333");
            o.ApiKey = "test-key";
            o.AllowDeterministicEmbeddingStubWithRestStore = true;
        });
        services.UseQdrantRestVectorStore();
        using var provider = services.BuildServiceProvider();

        Assert.IsType<DeterministicEmbeddingStub>(provider.GetRequiredService<IEmbeddingGenerator>());
        Assert.IsType<QdrantVectorStoreRest>(provider.GetRequiredService<IVectorStore>());
    }

    [Fact]
    public void UseQdrantRestVectorStoreResolvesRestStoreWhenConfigured()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IEmbeddingGenerator>(new FixedDimensionEmbeddingGenerator(8));
        services.AddQdrantVactor(o =>
        {
            o.Enabled = true;
            o.SubscribeToAgentEvents = false;
            o.Endpoint = new Uri("http://qdrant.test:6333");
            o.ApiKey = "test-key";
        });
        services.UseQdrantRestVectorStore();
        using var provider = services.BuildServiceProvider();

        Assert.IsType<QdrantVectorStoreRest>(provider.GetRequiredService<IVectorStore>());
    }

    [Fact]
    public void InMemoryDevModeAllowsDeterministicStubWithoutOptIn()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddQdrantVactor(o =>
        {
            o.Enabled = true;
            o.SubscribeToAgentEvents = false;
            o.Endpoint = new Uri("http://qdrant.test:6333");
        });
        using var provider = services.BuildServiceProvider();

        Assert.IsType<DeterministicEmbeddingStub>(provider.GetRequiredService<IEmbeddingGenerator>());
        Assert.IsType<InMemoryVectorStore>(provider.GetRequiredService<IVectorStore>());
        Assert.Equal(8, provider.GetRequiredService<IOptions<QdrantVactorOptions>>().Value.VectorSize);
    }

    [Fact]
    public void UseQdrantRestVectorStoreFailsClosedWithoutApiKey()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IEmbeddingGenerator>(new FixedDimensionEmbeddingGenerator(8));
        services.AddQdrantVactor(o =>
        {
            o.Enabled = true;
            o.SubscribeToAgentEvents = false;
            o.Endpoint = new Uri("http://qdrant.test:6333");
        });
        services.UseQdrantRestVectorStore();
        using var provider = services.BuildServiceProvider();

        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<IVectorStore>());
    }

    [Fact]
    public async Task DimensionMismatchIsReportedAtFirstUseWithoutLeakingContent()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IEmbeddingGenerator>(new FixedDimensionEmbeddingGenerator(3));
        services.AddSingleton<IAgentScopeAuthorizer, AllowAllAuthorizer>();
        services.AddQdrantVactor(o =>
        {
            o.Enabled = true;
            o.SubscribeToAgentEvents = false;
            o.Endpoint = new Uri("http://qdrant.test:6333");
            o.VectorSize = 8;
        });
        using var provider = services.BuildServiceProvider();
        var memory = provider.GetRequiredService<IAgentSemanticMemory>();

        var upsertError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            memory.UpsertAsync(new("doc-1", "tenant-a", "agent-a", "secret document content")));
        Assert.Contains("dimension", upsertError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret document content", upsertError.Message, StringComparison.Ordinal);

        var searchError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            memory.SearchAsync(new("tenant-a", "agent-a", "secret query text", 5)));
        Assert.Contains("dimension", searchError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret query text", searchError.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidatorRejectsNonPositiveVectorSize()
    {
        var result = new QdrantVactorOptionsValidator().Validate(null, new QdrantVactorOptions
        {
            Enabled = true,
            Endpoint = new Uri("http://q:6333"),
            VectorSize = 0
        });
        Assert.True(result.Failed);
    }

    private sealed class FixedDimensionEmbeddingGenerator(int dimension) : IEmbeddingGenerator
    {
        public ValueTask<ReadOnlyMemory<float>> GenerateAsync(string text, CancellationToken cancellationToken)
        {
            var vector = new float[dimension];
            vector[0] = 1f;
            return ValueTask.FromResult<ReadOnlyMemory<float>>(vector);
        }
    }

    private sealed class AllowAllAuthorizer : IAgentScopeAuthorizer
    {
        public bool Authorize(string tenantId, string agentId) => true;
    }
}
