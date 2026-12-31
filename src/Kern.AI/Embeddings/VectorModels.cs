namespace Kern.AI.Embeddings;

/// <summary>
/// A document with its text content, dense embedding vector, optional metadata, and logical namespace.
/// </summary>
public sealed record VectorDocument(
    string Id,
    string Content,
    ReadOnlyMemory<float> Embedding,
    IReadOnlyDictionary<string, string>? Metadata = null,
    string? Namespace = null);

/// <summary>
/// Ranked search match returned by <see cref="IKernVectorStore.SearchAsync"/>.
/// </summary>
public sealed record VectorSearchResult(
    string Id,
    string Content,
    double Score,
    double VectorScore,
    double KeywordScore,
    IReadOnlyDictionary<string, string> Metadata,
    string Namespace);

/// <summary>
/// Query options for vector similarity and optional hybrid full-text + vector ranking.
/// </summary>
public sealed class VectorSearchOptions
{
    public int Limit { get; set; } = 10;

    public string? Namespace { get; set; }

    public string? KeywordQuery { get; set; }

    public double VectorWeight { get; set; } = 0.7;

    public double KeywordWeight { get; set; } = 0.3;

    public double MinScore { get; set; } = double.NegativeInfinity;
}

internal static class VectorStoreValidation
{
    public const string DefaultNamespace = "default";
    public const int MaxIdLength = 256;
    public const int MaxNamespaceLength = 128;
    public const int MaxSearchLimit = 1000;

    public static string NormalizeNamespace(string? vectorNamespace)
    {
        if (string.IsNullOrWhiteSpace(vectorNamespace))
        {
            return DefaultNamespace;
        }

        string trimmed = vectorNamespace.Trim();
        if (trimmed.Length > MaxNamespaceLength)
        {
            throw new ArgumentException(
                $"Vector namespace must be at most {MaxNamespaceLength} characters.",
                nameof(vectorNamespace));
        }

        return trimmed;
    }

    public static string ValidateId(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        string trimmed = id.Trim();
        if (trimmed.Length > MaxIdLength)
        {
            throw new ArgumentException(
                $"Vector document ID must be at most {MaxIdLength} characters.",
                nameof(id));
        }

        return trimmed;
    }

    public static void ValidateDocument(VectorDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        _ = ValidateId(document.Id);
        ArgumentNullException.ThrowIfNull(document.Content);
        _ = NormalizeNamespace(document.Namespace);
        ValidateEmbedding(document.Embedding.Span, nameof(document));
    }

    public static void ValidateEmbedding(ReadOnlySpan<float> embedding, string paramName)
    {
        if (embedding.IsEmpty)
        {
            throw new ArgumentException("Embedding vector cannot be empty.", paramName);
        }

        for (int i = 0; i < embedding.Length; i++)
        {
            if (!float.IsFinite(embedding[i]))
            {
                throw new ArgumentException(
                    $"Embedding vector contains a non-finite value at index {i}.",
                    paramName);
            }
        }
    }

    public static VectorSearchOptions ValidateSearchOptions(VectorSearchOptions? options)
    {
        VectorSearchOptions effective = options ?? new VectorSearchOptions();

        if (effective.Limit is < 1 or > MaxSearchLimit)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                effective.Limit,
                $"Search limit must be between 1 and {MaxSearchLimit}.");
        }

        if (!double.IsFinite(effective.VectorWeight) || effective.VectorWeight < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                effective.VectorWeight,
                "VectorWeight must be a non-negative finite number.");
        }

        if (!double.IsFinite(effective.KeywordWeight) || effective.KeywordWeight < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                effective.KeywordWeight,
                "KeywordWeight must be a non-negative finite number.");
        }

        if (!double.IsFinite(effective.VectorWeight + effective.KeywordWeight))
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "The sum of VectorWeight and KeywordWeight must be finite.");
        }

        if (double.IsNaN(effective.MinScore))
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                effective.MinScore,
                "MinScore cannot be NaN.");
        }

        _ = NormalizeNamespace(effective.Namespace);
        return effective;
    }

    public static double ComputeNorm(ReadOnlySpan<float> vector)
    {
        double sumSquares = 0;
        for (int i = 0; i < vector.Length; i++)
        {
            double value = vector[i];
            sumSquares += value * value;
        }

        return Math.Sqrt(sumSquares);
    }

    public static double ComputeCosineSimilarity(
        ReadOnlySpan<float> left,
        double leftNorm,
        ReadOnlySpan<float> right,
        double rightNorm)
    {
        if (left.Length != right.Length || leftNorm <= 0 || rightNorm <= 0)
        {
            return 0;
        }

        double dot = 0;
        for (int i = 0; i < left.Length; i++)
        {
            dot += (double)left[i] * right[i];
        }

        return dot / (leftNorm * rightNorm);
    }

    public static Dictionary<string, string> CloneMetadata(IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null || metadata.Count == 0)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        Dictionary<string, string> copy = new(metadata.Count, StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> pair in metadata)
        {
            copy[pair.Key] = pair.Value;
        }

        return copy;
    }
}
