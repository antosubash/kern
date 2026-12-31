namespace Kern.AI.Embeddings;

/// <summary>
/// Thread-safe in-memory <see cref="IKernVectorStore"/> supporting exact cosine similarity and
/// optional keyword hybrid scoring for tests and zero-config local development.
/// </summary>
public sealed class InMemoryVectorStore : IKernVectorStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(string Namespace, string Id), StoredVector> _documents = [];

    public Task UpsertAsync(VectorDocument document, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        VectorStoreValidation.ValidateDocument(document);

        StoredVector stored = CreateStored(document);
        lock (_gate)
        {
            _documents[(stored.Namespace, stored.Id)] = stored;
        }

        return Task.CompletedTask;
    }

    public Task UpsertBatchAsync(IEnumerable<VectorDocument> documents, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documents);
        cancellationToken.ThrowIfCancellationRequested();

        List<StoredVector> validated = [];
        foreach (VectorDocument document in documents)
        {
            VectorStoreValidation.ValidateDocument(document);
            validated.Add(CreateStored(document));
        }

        lock (_gate)
        {
            foreach (StoredVector stored in validated)
            {
                _documents[(stored.Namespace, stored.Id)] = stored;
            }
        }

        return Task.CompletedTask;
    }

    public Task<VectorDocument?> GetAsync(
        string id,
        string? vectorNamespace = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string normalizedId = VectorStoreValidation.ValidateId(id);
        string normalizedNamespace = VectorStoreValidation.NormalizeNamespace(vectorNamespace);

        StoredVector? stored;
        lock (_gate)
        {
            _documents.TryGetValue((normalizedNamespace, normalizedId), out stored);
        }

        if (stored is null)
        {
            return Task.FromResult<VectorDocument?>(null);
        }

        VectorDocument copy = new(
            stored.Id,
            stored.Content,
            stored.Embedding.ToArray(),
            VectorStoreValidation.CloneMetadata(stored.Metadata),
            stored.Namespace);

        return Task.FromResult<VectorDocument?>(copy);
    }

    public Task<bool> DeleteAsync(
        string id,
        string? vectorNamespace = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string normalizedId = VectorStoreValidation.ValidateId(id);
        string normalizedNamespace = VectorStoreValidation.NormalizeNamespace(vectorNamespace);

        bool removed;
        lock (_gate)
        {
            removed = _documents.Remove((normalizedNamespace, normalizedId));
        }

        return Task.FromResult(removed);
    }

    public Task<IReadOnlyList<VectorSearchResult>> SearchAsync(
        ReadOnlyMemory<float> queryEmbedding,
        VectorSearchOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        VectorStoreValidation.ValidateEmbedding(queryEmbedding.Span, nameof(queryEmbedding));
        VectorSearchOptions effective = VectorStoreValidation.ValidateSearchOptions(options);

        string targetNamespace = VectorStoreValidation.NormalizeNamespace(effective.Namespace);
        double queryNorm = VectorStoreValidation.ComputeNorm(queryEmbedding.Span);
        string[] queryTerms = ExtractKeywordTerms(effective.KeywordQuery);
        bool useHybrid = queryTerms.Length > 0;
        double totalWeight = effective.VectorWeight + effective.KeywordWeight;

        List<StoredVector> candidates = [];
        lock (_gate)
        {
            foreach (StoredVector entry in _documents.Values)
            {
                if (string.Equals(entry.Namespace, targetNamespace, StringComparison.Ordinal) &&
                    entry.Embedding.Length == queryEmbedding.Length)
                {
                    candidates.Add(entry);
                }
            }
        }

        List<VectorSearchResult> results = new(candidates.Count);
        ReadOnlySpan<float> querySpan = queryEmbedding.Span;

        foreach (StoredVector candidate in candidates)
        {
            double vectorScore = VectorStoreValidation.ComputeCosineSimilarity(
                querySpan,
                queryNorm,
                candidate.Embedding,
                candidate.Norm);

            double keywordScore = useHybrid
                ? ComputeKeywordScore(candidate.Content, queryTerms)
                : 0;

            double score = useHybrid && totalWeight > 0
                ? ((effective.VectorWeight * vectorScore) + (effective.KeywordWeight * keywordScore)) / totalWeight
                : vectorScore;

            if (score < effective.MinScore)
            {
                continue;
            }

            results.Add(new VectorSearchResult(
                candidate.Id,
                candidate.Content,
                score,
                vectorScore,
                keywordScore,
                VectorStoreValidation.CloneMetadata(candidate.Metadata),
                candidate.Namespace));
        }

        results.Sort(static (left, right) =>
        {
            int scoreOrder = right.Score.CompareTo(left.Score);
            return scoreOrder != 0 ? scoreOrder : string.Compare(left.Id, right.Id, StringComparison.Ordinal);
        });

        if (results.Count > effective.Limit)
        {
            results.RemoveRange(effective.Limit, results.Count - effective.Limit);
        }

        return Task.FromResult<IReadOnlyList<VectorSearchResult>>(results);
    }

    private static StoredVector CreateStored(VectorDocument document)
    {
        string normalizedId = VectorStoreValidation.ValidateId(document.Id);
        string normalizedNamespace = VectorStoreValidation.NormalizeNamespace(document.Namespace);
        float[] embeddingCopy = document.Embedding.ToArray();
        double norm = VectorStoreValidation.ComputeNorm(embeddingCopy);

        return new StoredVector(
            normalizedId,
            normalizedNamespace,
            document.Content,
            embeddingCopy,
            norm,
            VectorStoreValidation.CloneMetadata(document.Metadata));
    }

    private static string[] ExtractKeywordTerms(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        HashSet<string> terms = new(StringComparer.OrdinalIgnoreCase);
        int start = -1;

        for (int i = 0; i <= query.Length; i++)
        {
            bool isWordChar = i < query.Length && char.IsLetterOrDigit(query[i]);
            if (isWordChar)
            {
                if (start < 0)
                {
                    start = i;
                }
            }
            else if (start >= 0)
            {
                terms.Add(query[start..i]);
                start = -1;
            }
        }

        return [.. terms];
    }

    private static double ComputeKeywordScore(string content, string[] queryTerms)
    {
        if (queryTerms.Length == 0 || string.IsNullOrEmpty(content))
        {
            return 0;
        }

        int matches = 0;
        for (int i = 0; i < queryTerms.Length; i++)
        {
            if (content.Contains(queryTerms[i], StringComparison.OrdinalIgnoreCase))
            {
                matches++;
            }
        }

        return (double)matches / queryTerms.Length;
    }

    private sealed record StoredVector(
        string Id,
        string Namespace,
        string Content,
        float[] Embedding,
        double Norm,
        Dictionary<string, string> Metadata);
}
