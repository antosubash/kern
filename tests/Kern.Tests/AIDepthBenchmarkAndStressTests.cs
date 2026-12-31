using Kern.AI.Embeddings;
using Kern.AI.Failover;
using Kern.AI.Streaming;
using Kern.Data.Testing;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using System.Text.Json;

namespace Kern.Tests;

public sealed class AIDepthBenchmarkAndStressTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private static readonly float[] _vecX = [1f, 0f, 0f];
    private static readonly float[] _vecY = [0f, 1f, 0f];

    [Fact]
    public async Task Failover_ProviderTimeoutFailsOverToSecondary_CallerCancelPropagates()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        TimeoutChatClient timingOutPrimary = new();
        StaticReplyChatClient healthySecondary = new("recovered-from-timeout");

        using KernFailoverChatClient failover = new([
            new NamedChatClient("primary-timeout", timingOutPrimary),
            new NamedChatClient("secondary-ok", healthySecondary),
        ]);

        ChatResponse response = await failover.GetResponseAsync([new ChatMessage(ChatRole.User, "ping")], cancellationToken: ct);
        Assert.Equal("recovered-from-timeout", response.Text);

        using CancellationTokenSource cts = new();
        await cts.CancelAsync();
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => failover.GetResponseAsync([new ChatMessage(ChatRole.User, "ping")], cancellationToken: cts.Token));
    }

    [Fact]
    public async Task VectorStore_SharedContractAndPunctuationKeywordParity_InMemoryAndPostgres()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        InMemoryVectorStore inMemory = new();
        await VerifySharedContractAsync(inMemory, ct);

        string adminUrl = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL") ?? _defaultPostgresConnectionString;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(adminUrl, cancellationToken: ct);
        await using PostgresVectorStore postgres = new(database.ConnectionString, TimeProvider.System);
        await VerifySharedContractAsync(postgres, ct);
    }

    [Fact]
    public async Task SseStreaming_RejectsIndentedJsonOptions()
    {
        DefaultHttpContext httpContext = new();
        httpContext.Response.Body = new MemoryStream();
        StaticReplyChatClient client = new("ok");
        IResult result = KernAIStreamingResults.StreamChat(
            client,
            "hi",
            jsonOptions: new JsonSerializerOptions { WriteIndented = true });

        _ = await Assert.ThrowsAsync<ArgumentException>(() => result.ExecuteAsync(httpContext));
    }

    [Fact]
    public async Task VectorStore_BenchmarkAndConcurrentStress_InMemoryVsPostgres()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (int warmup, int iterations) = HotPathBenchmarkMetrics.GetCounts();

        InMemoryVectorStore inMemory = new();
        await RunVectorBenchAndStressAsync("InMemory", inMemory, warmup, iterations, ct);

        string adminUrl = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL") ?? _defaultPostgresConnectionString;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(adminUrl, cancellationToken: ct);
        await using PostgresVectorStore postgres = new(database.ConnectionString, TimeProvider.System);
        await RunVectorBenchAndStressAsync("PostgreSQL", postgres, warmup, Math.Min(iterations, 100), ct);
    }

    private static async Task VerifySharedContractAsync(IKernVectorStore store, CancellationToken ct)
    {
        await store.UpsertAsync(
            new VectorDocument("doc-1", "PostgreSQL full text and vector search", _vecX),
            ct);
        await store.UpsertAsync(
            new VectorDocument("doc-2", "Unrelated document", _vecY),
            ct);

        // Punctuation-only KeywordQuery must fall back to pure vector score (1.0) on both drivers.
        IReadOnlyList<VectorSearchResult> results = await store.SearchAsync(
            _vecX,
            new VectorSearchOptions { KeywordQuery = "!!!", MinScore = 0.9 },
            ct);

        VectorSearchResult match = Assert.Single(results);
        Assert.Equal("doc-1", match.Id);
        Assert.True(match.Score >= 0.99);

        // Weight overflow must be rejected.
        _ = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.SearchAsync(
            _vecX,
            new VectorSearchOptions { VectorWeight = double.MaxValue, KeywordWeight = double.MaxValue },
            ct));
    }

    private static async Task RunVectorBenchAndStressAsync(
        string label,
        IKernVectorStore store,
        int warmup,
        int iterations,
        CancellationToken ct)
    {
        ScriptedEmbeddingGenerator generator = new(dimensions: 16);

        // Concurrent stress: 8 workers upserting 20 docs each = 160 docs.
        const int workers = 8;
        const int perWorker = 20;
        Task[] upsertTasks = new Task[workers];
        for (int w = 0; w < workers; w++)
        {
            int workerId = w;
            upsertTasks[w] = Task.Run(async () =>
            {
                for (int i = 0; i < perWorker; i++)
                {
                    string text = $"worker-{workerId} document-{i} kern vector search";
                    GeneratedEmbeddings<Embedding<float>> emb = await generator.GenerateAsync([text], cancellationToken: ct);
                    await store.UpsertAsync(
                        new VectorDocument($"w{workerId}-d{i}", text, emb[0].Vector, Namespace: "bench"),
                        ct);
                }
            }, ct);
        }

        await Task.WhenAll(upsertTasks);

        GeneratedEmbeddings<Embedding<float>> queryEmb = await generator.GenerateAsync(["worker-3 document-5 kern vector search"], cancellationToken: ct);
        VectorSearchOptions searchOptions = new()
        {
            Namespace = "bench",
            Limit = 5,
            KeywordQuery = "vector search",
        };

        HotPathBenchmarkMetrics.BenchmarkResult result = await HotPathBenchmarkMetrics.MeasureAsync(
            $"Vector Hybrid Search [{label}, 160 docs]",
            warmup: Math.Min(warmup, 20),
            iterations: iterations,
            async _ =>
            {
                IReadOnlyList<VectorSearchResult> hits = await store.SearchAsync(queryEmb[0].Vector, searchOptions, ct);
                Assert.NotEmpty(hits);
            });

        HotPathBenchmarkMetrics.WriteResult(result);
    }

    private sealed class TimeoutChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new TaskCanceledException("Simulated HTTP client timeout");

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new TaskCanceledException("Simulated HTTP stream timeout");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class StaticReplyChatClient : IChatClient
    {
        private readonly string _reply;

        public StaticReplyChatClient(string reply) => _reply = reply;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, _reply)));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, _reply);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
