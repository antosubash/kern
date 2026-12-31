# AI SDK Depth (`Kern.AI`)

- Added `KernAIStreamingResults` (`src/Kern.AI/Streaming/KernAIStreamingResults.cs`) for streaming `IChatClient.GetStreamingResponseAsync` chunks as HTTP Server-Sent Events (`text/event-stream`) with JSON data frames, `[DONE]` sentinel, and `CancellationToken` propagation.
- Added `KernAIRealtimeBridge` (`src/Kern.AI/Streaming/KernAIRealtimeBridge.cs`) to bridge streamed `IChatClient` chunks onto `IKernBroadcaster` channels with monotonic sequence numbers and a completion marker.
- Added `KernFailoverChatClient` (`src/Kern.AI/Failover/KernFailoverChatClient.cs`) wrapping an ordered list of `NamedChatClient` providers with automatic failover, `OperationCanceledException` propagation, and redacted `KernDiagnostics.AISource` telemetry (provider name and outcome only).
- Added `KernStructuredOutputExtensions.GetStructuredResponseAsync<T>` (`src/Kern.AI/Structured/KernStructuredOutputExtensions.cs`) enforcing strict `JsonUnmappedMemberHandling.Disallow` validation and clean `KernStructuredOutputException` errors.
- Added `IKernVectorStore`, `VectorModels`, `InMemoryVectorStore`, `PostgresVectorStore` (native `kern_ai_vectors` table with `double precision[]` embeddings and stored `tsvector` hybrid FTS+vector ranking requiring zero external extensions), and `ScriptedEmbeddingGenerator`, registered automatically in `AddKernAI`.
