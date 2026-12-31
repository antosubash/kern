namespace Kern.AI.Embeddings;

/// <summary>
/// Multi-node vector storage and similarity/hybrid search abstraction for <c>Kern.AI</c>.
/// </summary>
public interface IKernVectorStore
{
    Task UpsertAsync(VectorDocument document, CancellationToken cancellationToken = default);

    Task UpsertBatchAsync(IEnumerable<VectorDocument> documents, CancellationToken cancellationToken = default);

    Task<VectorDocument?> GetAsync(
        string id,
        string? vectorNamespace = null,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteAsync(
        string id,
        string? vectorNamespace = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<VectorSearchResult>> SearchAsync(
        ReadOnlyMemory<float> queryEmbedding,
        VectorSearchOptions? options = null,
        CancellationToken cancellationToken = default);
}
