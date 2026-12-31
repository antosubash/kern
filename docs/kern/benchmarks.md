# Benchmarks

Kern ships a reproducible hot-path benchmark suite in `tests/Kern.Tests/` that measures real request pipelines, authentication flows, distributed backing stores, and signed-URL generation without external network dependencies.

## Benchmark Classes

| Class | Coverage |
| --- | --- |
| `PlainRequestBenchmarkTests` | Default `KernApp` `GET /api/ping` overhead versus a raw ASP.NET Core Minimal API (`1,000` measured requests, `< 10.0x` ceiling). |
| `HotPathBenchmarkTests` | Raw Minimal API vs default `KernApp` vs full `Kern.Playground` stack (`AppOptions.Create()`), `Authorization: Bearer` API-token auth (first-use write vs steady-state throttled read), cookie session lookup (`IAuthSessionStore.GetActiveByKeyHashAsync`), and `HybridCache` L2 hits (both raw `IKernCacheStore.GetAsync` and `HybridCache.GetOrCreateAsync` with L1 disabled). |
| `StorageAndRateLimitBenchmarkTests` | Fixed-window allow-path decisions (`IRateLimitStore.TryAcquireFixedWindowAsync`) and signed download/upload URL creation (`InMemoryStorage`, `LocalFileStorage`, and offline `S3Storage` SigV4 signing). |

## Running the Benchmarks

### Fast CI / default run (`300` iterations)

```bash
dotnet build Kern.slnx -c Release --no-restore -warnaserror
dotnet test --solution Kern.slnx -c Release --no-build -- --filter-class "*BenchmarkTests"
```

### Full Release baseline with live latency output (`2,000` iterations)

Set `KERN_TEST_POSTGRES_URL` and `KERN_TEST_REDIS_URL` to include PostgreSQL and Redis drivers (when unset, `InMemory`, `LocalFileStorage`, and offline `S3Storage` still execute and skipped drivers are logged explicitly). Run sequentially with `-parallelMode none` to avoid self-contention between benchmark classes:

```bash
export KERN_TEST_POSTGRES_URL="Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern"
export KERN_TEST_REDIS_URL="127.0.0.1:6379"
export KERN_BENCH_ITERATIONS=2000

dotnet build Kern.slnx -c Release --no-restore -warnaserror
dotnet ./tests/Kern.Tests/bin/Release/net11.0/Kern.Tests.dll \
  -class "*BenchmarkTests" \
  -showLiveOutput \
  -parallelMode none \
  -noLogo
```

## Environment Variables & Isolation

| Variable | Default | Purpose |
| --- | --- | --- |
| `KERN_BENCH_ITERATIONS` | `300` | Number of measured operations per benchmark (strictly validated as a positive integer). Warmup runs `min(100, max(20, iterations / 5))` iterations. |
| `KERN_TEST_POSTGRES_URL` | *(unset)* | PostgreSQL admin connection string. Every Postgres benchmark provisions an isolated database via `KernPostgresTestDatabase` and drops it on disposal. |
| `KERN_TEST_REDIS_URL` | *(unset)* | Redis connection string. Every Redis benchmark isolates keys with a unique `KeyPrefix` and removes only its own keys on completion (never flushes Redis). |

## Methodology

- **Production clocks:** PostgreSQL and Redis benchmarks run with `useClientClock: false` so every call exercises authoritative database `now()` or Redis server `TIME` inside atomic Lua scripts.
- **Per-operation latency:** Each measured operation is timed via `Stopwatch.GetTimestamp()` / `Stopwatch.GetElapsedTime(...)`, sorted, and summarized as total time (`ms`), throughput (`RPS`), mean, `p50`, `p95`, and `p99` (nearest-rank).
- **API token cold vs warm path:** First-use measurements pre-create `warmup + iterations` distinct tokens so every measured HTTP request executes the `SELECT` + `UPDATE last_used_at` write path; steady-state measurements warm one token and hit the throttled read-only `SELECT` path.
- **`HybridCache` L2 isolation:** Entries are seeded through `HybridCache.SetAsync`, confirmed present in L2, and then read with `DisableLocalCacheRead | DisableLocalCacheWrite | DisableDistributedCacheWrite` so every iteration measures L2 fetch and deserialization without L1 short-circuiting or writeback noise.
- **Rate-limit allow path:** `permitLimit` is set to `warmup + iterations + 1000` with a 1-hour window so every measured call exercises the allow-path upsert/script rather than rejections.
- **Offline S3 signing:** `S3Storage` targets a non-routable local endpoint (`https://s3.local.invalid`) with dummy test credentials and `TimeProvider.System` (AWSSDK.S3 validates presigned expiry against wall clock). SigV4 presigning performs zero network I/O.
- **Overhead assertions:** `PlainPingRequest_RawVsKernAppVsFullPlayground` asserts default `KernApp` stays `< 10.0x` and full `Kern.Playground` stays `< 25.0x` raw Minimal API total elapsed time.

## Baseline Results (Release, `KERN_BENCH_ITERATIONS=2000`)

Recorded with .NET 11 (`net11.0|x64`), Release configuration, `-parallelMode none`, against local PostgreSQL and Redis services.

> **Note on host contention:** Absolute PostgreSQL and Redis latencies below were captured on a shared 4-core Linux runner experiencing high concurrent CPU/DB load (load average ~`27.5` from parallel worktree soak tests). Treat the **relative ratios** (`KernApp` vs raw, `Full Playground` vs raw, first-use vs steady-state, Redis vs PostgreSQL) as the primary baseline signal, and re-run on an idle host when comparing absolute millisecond targets.

| Benchmark | Driver / Mode | Ops | Total (ms) | RPS | Mean (ms) | p50 (ms) | p95 (ms) | p99 (ms) |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| `Plain GET /api/ping` | Raw Minimal API | 2000 | 562.51 | 3,556 | 0.2811 | 0.1173 | 0.8213 | 3.0875 |
| `Plain GET /api/ping` | `KernApp` default (`0.67x`) | 2000 | 375.98 | 5,319 | 0.1878 | 0.1191 | 0.3134 | 1.5783 |
| `Plain GET /api/ping` | Full `Kern.Playground` (`1.16x`) | 2000 | 654.20 | 3,057 | 0.3269 | 0.2340 | 0.6573 | 2.8550 |
| `API Token Auth` | InMemory first-use | 2000 | 566.89 | 3,528 | 0.2833 | 0.2154 | 0.4905 | 2.1789 |
| `API Token Auth` | InMemory steady-state | 2000 | 591.25 | 3,383 | 0.2954 | 0.1935 | 0.5680 | 2.7974 |
| `API Token Auth` | PostgreSQL first-use (write) | 2000 | 64,425.31 | 31 | 32.2122 | 29.9486 | 47.9161 | 77.6283 |
| `API Token Auth` | PostgreSQL steady-state (read) | 2000 | 38,327.56 | 52 | 19.1633 | 17.4376 | 29.2058 | 39.4104 |
| `Auth Session Lookup` | InMemory | 2000 | 35.63 | 56,140 | 0.0177 | 0.0005 | 0.0021 | 0.0032 |
| `Auth Session Lookup` | PostgreSQL | 2000 | 48,375.39 | 41 | 24.1869 | 22.7446 | 36.4541 | 49.3169 |
| `Auth Session Lookup` | Redis | 2000 | 1,844.99 | 1,084 | 0.9223 | 0.5292 | 3.0430 | 4.6912 |
| `Cache L2 Store GetAsync` | InMemory | 2000 | 2.46 | 813,372 | 0.0011 | 0.0004 | 0.0023 | 0.0041 |
| `Cache L2 Store GetAsync` | PostgreSQL | 2000 | 39,736.79 | 50 | 19.8679 | 18.3777 | 32.5637 | 47.2297 |
| `Cache L2 Store GetAsync` | Redis | 2000 | 1,106.19 | 1,808 | 0.5529 | 0.3765 | 1.6461 | 3.6514 |
| `HybridCache L2 Hit` | InMemory | 2000 | 123.46 | 16,200 | 0.0616 | 0.0374 | 0.1473 | 0.3902 |
| `HybridCache L2 Hit` | PostgreSQL | 2000 | 48,288.69 | 41 | 24.1439 | 22.4552 | 39.4948 | 55.2284 |
| `HybridCache L2 Hit` | Redis | 2000 | 907.49 | 2,204 | 0.4535 | 0.3535 | 0.8880 | 2.9837 |
| `Rate Limit FixedWindow Allow` | InMemory | 2000 | 9.70 | 206,160 | 0.0047 | 0.0007 | 0.0008 | 0.0066 |
| `Rate Limit FixedWindow Allow` | PostgreSQL | 2000 | 100,447.23 | 20 | 50.2230 | 46.1441 | 85.2697 | 109.2622 |
| `Rate Limit FixedWindow Allow` | Redis | 2000 | 2,192.17 | 912 | 1.0959 | 0.5391 | 4.2474 | 7.9731 |
| `Storage Sign Download` | `InMemoryStorage` | 2000 | 30.24 | 66,127 | 0.0150 | 0.0098 | 0.0165 | 0.0639 |
| `Storage Sign Upload` | `InMemoryStorage` | 2000 | 59.38 | 33,681 | 0.0295 | 0.0113 | 0.0200 | 0.1431 |
| `Storage Sign Download` | `LocalFileStorage` | 2000 | 47.07 | 42,490 | 0.0234 | 0.0099 | 0.0183 | 0.1080 |
| `Storage Sign Upload` | `LocalFileStorage` | 2000 | 48.40 | 41,323 | 0.0241 | 0.0110 | 0.0182 | 0.0699 |
| `Storage Sign Download` | `S3Storage` (offline SigV4) | 2000 | 667.31 | 2,997 | 0.3335 | 0.1378 | 1.1404 | 4.2253 |
| `Storage Sign Upload` | `S3Storage` (offline SigV4) | 2000 | 416.32 | 4,804 | 0.2080 | 0.1316 | 0.3016 | 2.0959 |

`PlainRequestBenchmarkTests` also ran in the same suite (`1,000` requests): Raw `390.89 ms` (`2,558 RPS`), `KernApp` default `387.81 ms` (`2,579 RPS`), ratio `0.99x`.

## Key Takeaways & Follow-Up Notes

- **Full `Kern.Playground` overhead is minimal:** With all Playground packages wired in `AppOptions.Create()`, plain `GET /api/ping` median latency is `0.2340 ms` vs `0.1173 ms` raw (`1.16x` total wall time, well under the `25.0x` ceiling).
- **API-token `last_used_at` throttling pays off:** In PostgreSQL mode, the steady-state read-only `SELECT` path (`p50=17.44 ms`) is `1.68x` faster than first-use requests (`p50=29.95 ms`), which execute a second `UPDATE` round-trip. A future follow-up could collapse the cold-write branch into a single conditional CTE/upsert statement to eliminate the extra round-trip on first use.
- **Redis vs PostgreSQL for hot state:** On the same host under load, Redis outperformed PostgreSQL by roughly `26x` on session lookups, `36–53x` on L2 cache reads, and `46x` on fixed-window rate-limit decisions.
- **Storage signed URLs stay sub-millisecond:** Local HMAC-SHA256 signing (`InMemoryStorage` / `LocalFileStorage`) runs at ~`0.010 ms` `p50`; `AWSSDK.S3` SigV4 presigning runs at ~`0.13–0.14 ms` `p50` completely offline.
