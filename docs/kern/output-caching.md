# Multi-Node Output Caching & Conditional HTTP (`ETag` / `304`)

Kern wires ASP.NET Core's built-in `OutputCache` directly to `IKernCacheStore` (`KernOutputCacheStore`), giving every app multi-node HTTP output caching over **PostgreSQL**, **Redis** (`Kern.Redis`), or **InMemory** with zero extra packages, plus a lightweight `WithWeakETag()` filter for `304 Not Modified` conditional responses.

## Output Caching

`KernCachePackage` enables output caching by default (`EnableOutputCache = true`):

```csharp
routes.MapGet("/tasks/stats", handler)
    .CacheOutput(static policy => policy.Expire(TimeSpan.FromSeconds(30)).Tag("task-stats"))
    .WithWeakETag();
```

Evict a tag across every web node in O(1):

```csharp
await outputCacheStore.EvictByTagAsync("task-stats", cancellationToken);
```

Or via CLI:

```bash
kern cache:evict task-stats
```

## Security & Multi-Node Guarantees

- **Rule 14 safe defaults:** ASP.NET Core `OutputCache` never caches requests with `Authorization` or `Cookie` headers and never caches responses with `Set-Cookie`. `WithWeakETag()` also skips responses carrying `Set-Cookie`.
- **Hashed keys & tags:** `KernOutputCacheStore` SHA-256 hashes all cache keys and tags before storing them in `IKernCacheStore`.
- **O(1) cross-node tag eviction:** Tags use monotonic epoch tokens stored in `IKernCacheStore` so `EvictByTagAsync` invalidates every tagged entry across all nodes in a single write.
