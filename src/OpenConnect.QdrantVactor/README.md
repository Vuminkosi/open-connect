# OpenConnect.QdrantVactor

Qdrant-backed semantic memory for OpenConnect: vector indexing and agent-scoped
similarity search for recall (`OpenConnect.QdrantVactor`).

## Install

```bash
dotnet add package OpenConnect.QdrantVactor
```

Ships `net8.0`, `net9.0`, and `net10.0` assets; `net10.0` is the default for new consumers.

## How to use

```csharp
using OpenConnect.QdrantVactor;

services.AddSingleton<IEmbeddingGenerator, MyEmbeddingGenerator>(); // required for Qdrant REST store
services.AddQdrantVactor(options =>
{
    options.Enabled = true;
    options.Endpoint = new Uri("https://qdrant.example:6333");
    options.ApiKey = "<secret-from-vault>";
    options.VectorSize = 1536; // must match MyEmbeddingGenerator output length
});
services.UseQdrantRestVectorStore(); // swaps InMemoryVectorStore for the Qdrant REST store
```

`AddQdrantVactor` (`ServiceCollectionExtensions.cs`) registers the indexer, an
in-memory store, `DeterministicEmbeddingStub` (test/development-only SHA-256
placeholder of length 8), and `IAgentSemanticMemory`; `UseQdrantRestVectorStore`
replaces the store with the Qdrant REST implementation (requires an API key and a
valid endpoint). Agent scope is deny-by-default.

### Embedding generator and `VectorSize`

`DeterministicEmbeddingStub` is **not** a semantic embedding model. When `Enabled` is
`true` and `UseQdrantRestVectorStore()` is configured, startup options validation fails
closed unless the host registers a custom `IEmbeddingGenerator` or explicitly sets
`AllowDeterministicEmbeddingStubWithRestStore = true` for non-production development or
testing. In-memory development mode (without `UseQdrantRestVectorStore()`) allows the
stub without extra configuration.

`QdrantVactorOptions.VectorSize` (default `8`) must match the vector length produced by
the active `IEmbeddingGenerator` and the Qdrant collection schema. If the generator
returns a vector whose length does not match `VectorSize`, indexing, upsert, and search
fail at first use with a dimension error that does not include document or query content.

When event subscriptions are enabled, the host must register its own
`IProjectionReader` that retrieves authorized, sanitized content. Startup validation
rejects the built-in empty reader in that configuration. The DI-registered indexer logs
bounded skip or failure categories and event IDs without projection content, and
records skipped indexing operations separately from successful ones. A directly
constructed indexer does not automatically receive the host logger.

Semantic search returns store relevance scores in descending order; a missing score is represented as zero. The REST store requests vectors because its public `IVectorStore` result includes the vector. If a returned vector has the wrong configured dimension, the search fails with a dimension error instead of silently omitting the result. Error messages do not include vector or document contents.

## Semantic memory identity, deletion, and existing collections

Both `IAgentSemanticMemory` writes and `QdrantVactorIndexer` projections derive their
storage identity from the tenant, agent, and logical document ID. Reusing a document ID
in another scope therefore creates a separate point; writing it again in the same scope
replaces that scope's point. Search returns the logical document ID, so any ID returned
by `SearchAsync` (including indexer-created memories) can be passed to
`IAgentSemanticMemory.DeleteAsync` in the same tenant and agent scope to erase the
point. Deleting from another tenant or agent scope never removes the point. The REST
adapter keeps the scoped source ID in the Qdrant payload, so treat document IDs as data
stored in the collection.

`IAgentSemanticMemory.DeleteAsync` is idempotent and completes without error when no
point matches. Callers that need to distinguish removed vs absent points without
exposing content can use `SemanticMemorySearchProvider.DeleteWithResultAsync`, which
returns `MemoryDeletionOutcome.Deleted` or `MemoryDeletionOutcome.NotFound` for stores
that report removal (`InMemoryVectorStore`), or `MemoryDeletionOutcome.Acknowledged`
when the backend accepts the scoped delete without returning a match count
(`QdrantVectorStoreRest`). Delete operations also emit bounded vector telemetry
(`operation=delete`, `outcome=success|skipped|failure|cancelled`).

Existing unscoped points created before scoped identities were introduced are not automatically moved, overwritten, or deleted. They may still appear in searches, and new deletes target only the new scoped identity. A previous non-GUID logical ID cannot in general be recovered from its Qdrant UUID. Before upgrading an existing collection, use the authoritative source of each document and its tenant and agent to rebuild semantic-memory points in a separate collection, rebuild any required indexer points, validate counts and scoped searches, and then switch the configured collection. Retain the old collection until validation and the project's retention requirements are satisfied. Data already overwritten by an earlier cross-scope collision must be recovered from an authoritative source or backup.

## License

Same terms as the OpenConnect repository.
