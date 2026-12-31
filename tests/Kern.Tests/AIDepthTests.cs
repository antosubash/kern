using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Kern.AI;
using Kern.AI.Embeddings;
using Kern.AI.Failover;
using Kern.AI.Streaming;
using Kern.AI.Structured;
using Kern.AI.Testing;
using Kern.Core;
using Kern.Core.Diagnostics;
using Kern.Data.Testing;
using Kern.Realtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Tests;

public sealed class AIDepthTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private static readonly JsonSerializerOptions _webJsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly string[] _helloChunks = ["Hello", ", ", "Kern!"];
    private static readonly string[] _alphaBetaChunks = ["alpha", "-", "beta"];
    private static readonly string[] _okChunks = ["ok", "!"];
    private static readonly string[] _helloWorldInputs = ["hello", "world"];
    private static readonly string[] _worldInput = ["world"];
    private static readonly float[] _unit4 = [1f, 0f, 0f, 0f];
    private static readonly float[] _vec2 = [1f, 0f];
    private static readonly float[] _nanVec = [float.NaN, 1f];
    private static readonly float[] _queryX = [1f, 0f, 0f];
    private static readonly float[] _vecNearX1 = [0.95f, 0.05f, 0f];
    private static readonly float[] _vecNearX2 = [0.9f, 0.1f, 0f];
    private static readonly float[] _vecNearX3 = [0.85f, 0.15f, 0f];
    private static readonly float[] _vecY = [0f, 1f, 0f];
    private static readonly float[] _vecZ = [0f, 0f, 1f];

    private sealed record TaskExtraction(string Title, int Priority);

    [Fact]
    public async Task SseStreaming_StreamsJsonDataFramesAndDoneSentinel()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ChunkedChatClient chatClient = new(_helloChunks);

        KernOptions options = new()
        {
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
            Register = reg => reg.Bare(app =>
            {
                app.MapGet("/ai/stream", () => KernAIStreamingResults.StreamChat(chatClient, "Say hi"));
            }),
        };

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(ct);
        using HttpClient client = app.GetTestClient();

        HttpResponseMessage response = await client.GetAsync(new Uri("/ai/stream", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Headers.CacheControl?.NoCache);

        string body = await response.Content.ReadAsStringAsync(ct);
        string[] frames = body.Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(4, frames.Length);

        KernAIStreamChunk? chunk1 = ParseSseChunk(frames[0]);
        KernAIStreamChunk? chunk2 = ParseSseChunk(frames[1]);
        KernAIStreamChunk? chunk3 = ParseSseChunk(frames[2]);

        Assert.NotNull(chunk1);
        Assert.NotNull(chunk2);
        Assert.NotNull(chunk3);
        Assert.Equal(1, chunk1.Sequence);
        Assert.Equal("Hello", chunk1.Delta);
        Assert.Equal(2, chunk2.Sequence);
        Assert.Equal(", ", chunk2.Delta);
        Assert.Equal(3, chunk3.Sequence);
        Assert.Equal("Kern!", chunk3.Delta);
        Assert.Equal("data: [DONE]", frames[3]);
    }

    [Fact]
    public async Task SseStreaming_PropagatesCancellationToken()
    {
        using CancellationTokenSource cts = new();
        CancelingStreamChatClient chatClient = new(cts);

        DefaultHttpContext httpContext = new();
        httpContext.Response.Body = new MemoryStream();
        httpContext.RequestAborted = cts.Token;

        IResult result = KernAIStreamingResults.StreamChat(chatClient, "Stream until canceled");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => result.ExecuteAsync(httpContext));

        string written = Encoding.UTF8.GetString(((MemoryStream)httpContext.Response.Body).ToArray());
        Assert.Contains("\"delta\":\"first\"", written, StringComparison.Ordinal);
        Assert.DoesNotContain("[DONE]", written, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RealtimeBridge_BroadcastsSequenceNumberedChunksAndCompletionMarker()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ChunkedChatClient chatClient = new(_alphaBetaChunks);
        RecordingBroadcaster broadcaster = new();

        KernAIRealtimeStreamResult result = await chatClient.StreamToChannelAsync(
            broadcaster,
            "ai:chat:42",
            "Generate tokens",
            streamId: "stream-42",
            cancellationToken: ct);

        Assert.Equal("stream-42", result.StreamId);
        Assert.Equal(3, result.ChunkCount);
        Assert.Equal("alpha-beta", result.FullText);

        Assert.Equal(4, broadcaster.Events.Count);
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal("ai:chat:42", broadcaster.Events[i].Channel);
            Assert.Equal(KernAIRealtimeBridge.DeltaEventName, broadcaster.Events[i].EventName);
            KernAIRealtimeChunkEvent chunk = Assert.IsType<KernAIRealtimeChunkEvent>(broadcaster.Events[i].Payload);
            Assert.Equal("stream-42", chunk.StreamId);
            Assert.Equal(i + 1, chunk.Sequence);
        }

        Assert.Equal("ai:chat:42", broadcaster.Events[3].Channel);
        Assert.Equal(KernAIRealtimeBridge.CompletedEventName, broadcaster.Events[3].EventName);
        KernAIRealtimeCompletedEvent completed = Assert.IsType<KernAIRealtimeCompletedEvent>(broadcaster.Events[3].Payload);
        Assert.Equal("stream-42", completed.StreamId);
        Assert.Equal(3, completed.ChunkCount);
        Assert.True(completed.Completed);
    }

    [Fact]
    public async Task FailoverChatClient_PrimaryFails_SecondarySucceeds_AndEmitsRedactedTelemetry()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string secretPrompt = "TOP_SECRET_USER_PROMPT_999";
        const string secretKeyError = "Provider failed with sk-live-secret-key-12345";

        ThrowingChatClient primary = new(() => new HttpRequestException(secretKeyError));
        ScriptedChatClient secondary = new ScriptedChatClient().EnqueueText("fallback-ok");

        List<Activity> activities = [];
        using ActivityListener listener = new()
        {
            ShouldListenTo = source => string.Equals(source.Name, KernDiagnostics.AIName, StringComparison.Ordinal),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activities.Add,
        };
        ActivitySource.AddActivityListener(listener);

        using KernFailoverChatClient failover = new(
        [
            new NamedChatClient("openai-primary", primary),
            new NamedChatClient("anthropic-secondary", secondary),
        ]);

        ChatResponse response = await failover.GetResponseAsync(
            [new ChatMessage(ChatRole.User, secretPrompt)],
            cancellationToken: ct);

        Assert.Equal("fallback-ok", response.Text);
        Assert.Equal(1, primary.CallCount);
        Assert.Equal(1, secondary.CallCount);

        List<Activity> failoverActivities = [.. activities.Where(a => a.OperationName == "kern.ai.chat.failover")];
        Assert.Equal(2, failoverActivities.Count);

        Assert.Equal("openai-primary", failoverActivities[0].GetTagItem("kern.ai.provider"));
        Assert.Equal("failed", failoverActivities[0].GetTagItem("kern.ai.outcome"));
        Assert.Equal(ActivityStatusCode.Error, failoverActivities[0].Status);
        Assert.Null(failoverActivities[0].StatusDescription);

        Assert.Equal("anthropic-secondary", failoverActivities[1].GetTagItem("kern.ai.provider"));
        Assert.Equal("succeeded", failoverActivities[1].GetTagItem("kern.ai.outcome"));

        foreach (Activity activity in failoverActivities)
        {
            foreach (KeyValuePair<string, string?> tag in activity.Tags)
            {
                Assert.DoesNotContain(secretPrompt, tag.Value ?? string.Empty, StringComparison.Ordinal);
                Assert.DoesNotContain("sk-live-secret-key", tag.Value ?? string.Empty, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public async Task FailoverChatClient_Streaming_PrimaryFailsBeforeFirstChunk_SecondarySucceeds()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ThrowingChatClient primary = new(() => new InvalidOperationException("primary stream down"));
        ChunkedChatClient secondary = new(_okChunks);

        using KernFailoverChatClient failover = new(
        [
            new NamedChatClient("primary", primary),
            new NamedChatClient("secondary", secondary),
        ]);

        StringBuilder received = new();
        await foreach (ChatResponseUpdate update in failover.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")],
            cancellationToken: ct))
        {
            received.Append(update.Text);
        }

        Assert.Equal("ok!", received.ToString());
        Assert.Equal(1, primary.CallCount);
    }

    [Fact]
    public async Task FailoverChatClient_PropagatesOperationCanceledExceptionWithoutFailover()
    {
        using CancellationTokenSource cts = new();
        ThrowingChatClient primary = new(() =>
        {
            cts.Cancel();
            return new OperationCanceledException(cts.Token);
        });
        ScriptedChatClient secondary = new ScriptedChatClient().EnqueueText("should-not-run");

        using KernFailoverChatClient failover = new(
        [
            new NamedChatClient("primary", primary),
            new NamedChatClient("secondary", secondary),
        ]);

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            failover.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: cts.Token));

        Assert.Equal(1, primary.CallCount);
        Assert.Equal(0, secondary.CallCount);
    }

    [Fact]
    public async Task FailoverChatClient_AllProvidersFail_ThrowsAggregateException()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ThrowingChatClient primary = new(() => new InvalidOperationException("err-1"));
        ThrowingChatClient secondary = new(() => new TimeoutException("err-2"));

        using KernFailoverChatClient failover = new(
        [
            new NamedChatClient("primary", primary),
            new NamedChatClient("secondary", secondary),
        ]);

        AggregateException ex = await Assert.ThrowsAsync<AggregateException>(() =>
            failover.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: ct));

        Assert.Equal(2, ex.InnerExceptions.Count);
    }

    [Fact]
    public async Task StructuredOutput_DeserializesValidJsonAndSetsSchemaFormat()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ChatOptions? capturedOptions = null;

        ScriptedChatClient client = new ScriptedChatClient()
            .EnqueueResponse((_, opts) =>
            {
                capturedOptions = opts;
                return new ChatResponse(new ChatMessage(
                    ChatRole.Assistant,
                    "```json\n{\"title\":\"Ship AI SDK\",\"priority\":1}\n```"));
            });

        KernStructuredResponse<TaskExtraction> structured = await client.GetStructuredResponseAsync<TaskExtraction>(
            "Extract task",
            cancellationToken: ct);

        Assert.Equal("Ship AI SDK", structured.Value.Title);
        Assert.Equal(1, structured.Value.Priority);
        Assert.NotNull(capturedOptions);
        Assert.IsType<ChatResponseFormatJson>(capturedOptions.ResponseFormat);
    }

    [Fact]
    public async Task StructuredOutput_RejectsUnmappedFieldsAndMalformedJson()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ScriptedChatClient unmappedClient = new ScriptedChatClient()
            .EnqueueText("{\"title\":\"Ship\",\"priority\":1,\"unexpectedField\":true}");

        KernStructuredOutputException unmappedEx = await Assert.ThrowsAsync<KernStructuredOutputException>(() =>
            unmappedClient.GetStructuredResponseAsync<TaskExtraction>("Extract", cancellationToken: ct));
        Assert.Contains("TaskExtraction", unmappedEx.Message, StringComparison.Ordinal);

        ScriptedChatClient emptyClient = new ScriptedChatClient().EnqueueText("   ");
        await Assert.ThrowsAsync<KernStructuredOutputException>(() =>
            emptyClient.GetStructuredResponseAsync<TaskExtraction>("Extract", cancellationToken: ct));
    }

    [Fact]
    public async Task ScriptedEmbeddingGenerator_ReturnsScriptedAndDeterministicEmbeddings()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using ScriptedEmbeddingGenerator generator = new(dimensions: 4);
        generator.Script("hello", _unit4);

        GeneratedEmbeddings<Embedding<float>> first = await generator.GenerateAsync(_helloWorldInputs, cancellationToken: ct);
        GeneratedEmbeddings<Embedding<float>> second = await generator.GenerateAsync(_worldInput, cancellationToken: ct);

        Assert.Equal(2, first.Count);
        Assert.Equal(_unit4, first[0].Vector.ToArray());
        Assert.Equal(4, first[1].Vector.Length);
        Assert.Equal(first[1].Vector.ToArray(), second[0].Vector.ToArray());
        Assert.Equal(3, generator.CallCount);
    }

    [Fact]
    public async Task InMemoryVectorStore_SupportsCrudCosineSimilarityHybridSearchAndValidation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        InMemoryVectorStore store = new();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.UpsertAsync(new VectorDocument(" ", "bad", _vec2), ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.UpsertAsync(new VectorDocument("d1", "bad", ReadOnlyMemory<float>.Empty), ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.UpsertAsync(new VectorDocument("d1", "bad", _nanVec), ct));

        await store.UpsertBatchAsync(
        [
            new VectorDocument("doc-a", "PostgreSQL queue leasing guide", _vecNearX2, new Dictionary<string, string> { ["tag"] = "db" }),
            new VectorDocument("doc-b", "PostgreSQL hybrid vector search indexing", _vecNearX3, new Dictionary<string, string> { ["tag"] = "ai" }),
            new VectorDocument("doc-c", "Unrelated gardening notes", _vecZ),
            new VectorDocument("doc-other-ns", "PostgreSQL hybrid vector search", _queryX, Namespace: "tenant-2"),
        ], ct);

        VectorDocument? fetched = await store.GetAsync("doc-a", cancellationToken: ct);
        Assert.NotNull(fetched);
        Assert.Equal("db", fetched.Metadata!["tag"]);

        IReadOnlyList<VectorSearchResult> vectorOnly = await store.SearchAsync(
            _queryX,
            new VectorSearchOptions { Limit = 2 },
            ct);
        Assert.Equal(2, vectorOnly.Count);
        Assert.Equal("doc-a", vectorOnly[0].Id);
        Assert.Equal("doc-b", vectorOnly[1].Id);
        Assert.Equal(0, vectorOnly[0].KeywordScore);

        IReadOnlyList<VectorSearchResult> hybrid = await store.SearchAsync(
            _queryX,
            new VectorSearchOptions
            {
                Limit = 2,
                KeywordQuery = "hybrid vector indexing",
                VectorWeight = 0.4,
                KeywordWeight = 0.6,
            },
            ct);
        Assert.Equal(2, hybrid.Count);
        Assert.Equal("doc-b", hybrid[0].Id);
        Assert.True(hybrid[0].KeywordScore > hybrid[1].KeywordScore);

        Assert.True(await store.DeleteAsync("doc-a", cancellationToken: ct));
        Assert.False(await store.DeleteAsync("doc-a", cancellationToken: ct));
        Assert.Null(await store.GetAsync("doc-a", cancellationToken: ct));
    }

    [Fact]
    public async Task PostgresVectorStore_SupportsCrudCosineSimilarityAndHybridSearch()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: ct);

        await using PostgresVectorStore store = new(database.ConnectionString, TimeProvider.System);
        await store.EnsureSchemaAsync(ct);

        await store.UpsertBatchAsync(
        [
            new VectorDocument("pg-1", "PostgreSQL queue leasing architecture", _vecNearX1, new Dictionary<string, string> { ["area"] = "jobs" }),
            new VectorDocument("pg-2", "PostgreSQL hybrid vector search indexing guide", _vecNearX3, new Dictionary<string, string> { ["area"] = "ai" }),
            new VectorDocument("pg-3", "Gardening tomatoes in summer", _vecZ),
            new VectorDocument("pg-ns", "PostgreSQL hybrid vector search", _queryX, Namespace: "other"),
        ], ct);

        VectorDocument? fetched = await store.GetAsync("pg-1", cancellationToken: ct);
        Assert.NotNull(fetched);
        Assert.Equal("jobs", fetched.Metadata!["area"]);
        Assert.Equal(3, fetched.Embedding.Length);

        IReadOnlyList<VectorSearchResult> vectorOnly = await store.SearchAsync(
            _queryX,
            new VectorSearchOptions { Limit = 2 },
            ct);
        Assert.Equal(2, vectorOnly.Count);
        Assert.Equal("pg-1", vectorOnly[0].Id);
        Assert.Equal("pg-2", vectorOnly[1].Id);

        IReadOnlyList<VectorSearchResult> hybrid = await store.SearchAsync(
            _queryX,
            new VectorSearchOptions
            {
                Limit = 2,
                KeywordQuery = "hybrid vector indexing",
                VectorWeight = 0.2,
                KeywordWeight = 0.8,
            },
            ct);
        Assert.Equal(2, hybrid.Count);
        Assert.Equal("pg-2", hybrid[0].Id);
        Assert.True(hybrid[0].KeywordScore > 0);

        await store.UpsertAsync(
            new VectorDocument("pg-1", "Updated content", _vecY),
            ct);
        VectorDocument? updated = await store.GetAsync("pg-1", cancellationToken: ct);
        Assert.NotNull(updated);
        Assert.Equal("Updated content", updated.Content);

        Assert.True(await store.DeleteAsync("pg-1", cancellationToken: ct));
        Assert.False(await store.DeleteAsync("pg-1", cancellationToken: ct));
        Assert.Null(await store.GetAsync("pg-1", cancellationToken: ct));
    }

    [Fact]
    public void AddKernAI_RegistersInMemoryOrPostgresVectorStore()
    {
        ServiceCollection inMemoryServices = new();
        inMemoryServices.AddKernAI(_ => { });
        using ServiceProvider inMemoryProvider = inMemoryServices.BuildServiceProvider();
        Assert.IsType<InMemoryVectorStore>(inMemoryProvider.GetRequiredService<IKernVectorStore>());

        ServiceCollection postgresServices = new();
        postgresServices.AddKernAI(options => options.PostgresConnectionString = _defaultPostgresConnectionString);
        using ServiceProvider postgresProvider = postgresServices.BuildServiceProvider();
        Assert.IsType<PostgresVectorStore>(postgresProvider.GetRequiredService<IKernVectorStore>());
    }

    private static KernAIStreamChunk? ParseSseChunk(string frame)
    {
        Assert.StartsWith("data: ", frame, StringComparison.Ordinal);
        return JsonSerializer.Deserialize<KernAIStreamChunk>(frame["data: ".Length..], _webJsonOptions);
    }

    private static string GetAdminConnectionString() =>
        Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL") ?? _defaultPostgresConnectionString;

    private sealed class ChunkedChatClient : IChatClient
    {
        private readonly string[] _chunks;

        public ChunkedChatClient(string[] chunks)
        {
            _chunks = chunks;
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, string.Concat(_chunks))));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (string chunk in _chunks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Yield();
                yield return new ChatResponseUpdate(ChatRole.Assistant, chunk);
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class CancelingStreamChatClient : IChatClient
    {
        private readonly CancellationTokenSource _cts;

        public CancelingStreamChatClient(CancellationTokenSource cts)
        {
            _cts = cts;
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, "first");
            await _cts.CancelAsync();
            cancellationToken.ThrowIfCancellationRequested();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "second");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class ThrowingChatClient : IChatClient
    {
        private readonly Func<Exception> _exceptionFactory;

        public ThrowingChatClient(Func<Exception> exceptionFactory)
        {
            _exceptionFactory = exceptionFactory;
        }

        public int CallCount { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromException<ChatResponse>(_exceptionFactory());
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            CallCount++;
            await Task.Yield();
            if (CallCount >= 0)
            {
                throw _exceptionFactory();
            }

            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class RecordingBroadcaster : IKernBroadcaster
    {
        public List<(string Channel, string EventName, object? Payload)> Events { get; } = [];

        public Task BroadcastAsync(
            string channel,
            string eventName,
            object? payload = null,
            CancellationToken cancellationToken = default)
        {
            Events.Add((channel, eventName, payload));
            return Task.CompletedTask;
        }

        public Task InvalidateAsync(string channel, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
