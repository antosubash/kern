using Kern.AI.Embeddings;

namespace Kern.Tests;

internal static class UpgradeCompatibilityVectorStoreChecks
{
    private const string _docId = "upgrade-vector-doc-1";
    private const string _namespace = "upgrade-compat";
    private static readonly float[] _embedding = [0.8f, 0.6f, 0.0f];

    public static async Task SeedAsync(
        string connectionString,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        await using PostgresVectorStore store = new(connectionString, timeProvider, useClientClock: true);
        await store.EnsureSchemaAsync(cancellationToken);
        await store.UpsertAsync(
            new VectorDocument(
                _docId,
                "Kern durable upgrade vector probe document",
                _embedding,
                new Dictionary<string, string>(StringComparer.Ordinal) { ["stage"] = "pre-upgrade" },
                _namespace),
            cancellationToken);
    }

    public static async Task VerifyAsync(
        string connectionString,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        await using PostgresVectorStore upgradedStore = new(connectionString, timeProvider, useClientClock: true);
        await upgradedStore.EnsureSchemaAsync(cancellationToken);

        IReadOnlyList<VectorSearchResult> results = await upgradedStore.SearchAsync(
            _embedding,
            new VectorSearchOptions
            {
                Namespace = _namespace,
                KeywordQuery = "upgrade vector probe",
                Limit = 5,
            },
            cancellationToken);

        VectorSearchResult match = Assert.Single(results);
        Assert.Equal(_docId, match.Id);
        Assert.Equal(_namespace, match.Namespace);
        Assert.Equal("pre-upgrade", match.Metadata["stage"]);
        Assert.True(match.VectorScore > 0.99);
    }
}
