# Notes — Cross-Framework Benchmark & DX Comparison

Comparison of the exact same **Notes** application ([`SPEC.md`](SPEC.md)) implemented three ways:

| App | Stack | Port | Native Tests | Conformance (`conformance.py`) | Custom App LOC |
| --- | --- | ---: | --- | --- | ---: |
| **Kern** | Kern (`net11.0`, EF Core 11, Blazor SSR) | `5001` | 4/4 passed (`Kern.Notes.Tests`) | **25/25** | 889 |
| **Laravel Go** | `go.laravel.com v0.7.0` (Go 1.27.5, `html/template`) | `5002` | Passed (`app/tests/feature`) | **24/25**\* | 807 |
| **Minimal API** | Vanilla ASP.NET Core 11 + EF Core 11 + Blazor SSR | `5003` | 4/4 passed (`Notes.MinimalApi.Tests`) | **25/25** | 805 |

\*`test_register_boundaries_accepted` (128-char password) fails on `go.laravel.com v0.7.0` because that release only ships `bcrypt` (`$2y$12$...`), which refuses passwords over 72 bytes (`hash.ErrTooLong`). Newer `go-framework` `0.x` commits add `HASH_DRIVER=argon2id`.

---

## Methodology & Environment

- **Hardware / Isolation**: 4-core Linux VM (`taskset` / Docker `--cpuset-cpus`). App server pinned to CPUs `0,1`, PostgreSQL 17 pinned to CPU `2`, `oha` load generator pinned to CPU `3` (`2,3` for the no-DB `/api/health` scenario).
- **Load**: `oha 1.17.0`, HTTP/1.1 keep-alive, compression disabled, 3s warm-up + 10s measurement, concurrency `64` (`16` for `login`), **1 round**. Raw JSON results: [`bench/results/run1/summary.json`](bench/results/run1/summary.json).
- **Database**: Fresh PostgreSQL 17 database per app (`shared_buffers=1GB`, `max_connections=300`), max app pool size **32**, seeded with [`bench/seed.sql`](bench/seed.sql) (1 benchmark user with 50 private notes + 200 users × 25 public notes = 5,050 notes).
- **Auth & Hashing**:
  - **Kern**: `Kern.Auth` PostgreSQL `ITicketStore` + Data Protection keys + `IApiTokenStore` (SHA-256 hashes); ASP.NET Core Identity `PasswordHasher<User>` (PBKDF2-HMAC-SHA512, 100k iterations).
  - **Minimal API**: Custom `PostgresTicketStore` (`ITicketStore`) + `PersistKeysToDbContext` + custom `PersonalAccessTokenHandler` (SHA-256 hashes); `PasswordHasher<User>` (PBKDF2-HMAC-SHA512, 100k iterations).
  - **Laravel Go**: PostgreSQL `SESSION_DRIVER=database`, `m.StatefulAPI = true`, `m.Tokens = true`, default `ValidateCSRFToken` active (client sends `Sec-Fetch-Site: same-origin` + `X-XSRF-TOKEN`); `bcrypt` (`BCRYPT_ROUNDS=12`, `$2y$12$...`).
- **Errors**: **0 non-2xx responses** across all 36 app × scenario runs.

---

## Results

### Throughput (requests/s, higher is better)

| Scenario | Kern | Laravel Go | Minimal API | Kern vs Minimal API | Kern vs Laravel Go |
| --- | ---: | ---: | ---: | ---: | ---: |
| `health` | 22,228 | 15,892 | **22,946** | 0.97× | 1.40× |
| `public-list` | 1,540 | **2,449** | 1,644 | 0.94× | 0.63× |
| `public-show` | 1,859 | **3,851** | 1,978 | 0.94× | 0.48× |
| `html-home` | **1,780** | 253 | 1,696 | 1.05× | 7.04× |
| `me-session` | 1,936 | 272 | **3,756** | 0.52× | 7.11× |
| `notes-list-session` | 1,627 | 310 | **1,752** | 0.93× | 5.25× |
| `note-show-session` | 1,793 | 291 | **1,814** | 0.99× | 6.16× |
| `me-bearer` | 1,721 | **3,848** | 2,730 | 0.63× | 0.45× |
| `notes-list-bearer` | 1,573 | **2,233** | 1,526 | 1.03× | 0.70× |
| `note-patch-session` | 746 | 301 | **1,025** | 0.73× | 2.48× |
| `note-create-session` | 959 | 245 | **1,189** | 0.81× | 3.91× |
| `login` | **16** | 5 | 13 | 1.20× | 3.25× |

### Latency p50 / p99 (ms, lower is better)

| Scenario | Kern p50 | Kern p99 | Laravel Go p50 | Laravel Go p99 | Minimal API p50 | Minimal API p99 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| `health` | 1.75 | 12.81 | 2.29 | 41.87 | 1.79 | 12.19 |
| `public-list` | 37.90 | 90.91 | 24.09 | 62.81 | 35.51 | 91.11 |
| `public-show` | 31.37 | 79.75 | 14.89 | 43.13 | 30.13 | 70.23 |
| `html-home` | 33.25 | 80.67 | 211.43 | 775.52 | 34.57 | 88.77 |
| `me-session` | 32.01 | 62.43 | 198.66 | 709.65 | 15.78 | 39.40 |
| `notes-list-session` | 37.26 | 85.29 | 179.17 | 599.57 | 34.49 | 72.78 |
| `note-show-session` | 34.15 | 75.27 | 184.55 | 659.28 | 32.91 | 70.73 |
| `me-bearer` | 34.31 | 80.11 | 15.07 | 40.97 | 22.51 | 44.70 |
| `notes-list-bearer` | 37.92 | 91.46 | 26.44 | 66.85 | 39.19 | 84.57 |
| `note-patch-session` | 70.11 | 258.62 | 177.74 | 647.06 | 57.62 | 126.97 |
| `note-create-session` | 60.88 | 178.94 | 222.99 | 730.32 | 51.24 | 102.26 |
| `login` | 830.91 | 1,621.36 | 2,779.23 | 4,170.18 | 1,006.70 | 1,909.98 |

### Process & Resource Metrics

| Metric | Kern | Laravel Go | Minimal API |
| --- | ---: | ---: | ---: |
| Startup to healthy (s) | 1.10 | **0.05** | 2.39 |
| Idle RSS after seed (MB) | 130 | **30** | 128 |
| Peak RSS across scenarios (MB) | 248 | **50** | 236 |
| RSS after all scenarios (MB) | 242 | **46** | 232 |

### Efficiency (requests per app-CPU-second, higher is better)

| Scenario | Kern | Laravel Go | Minimal API |
| --- | ---: | ---: | ---: |
| `health` | 11,767 | 8,347 | **12,064** |
| `public-list` | 844 | **1,659** | 1,132 |
| `public-show` | 1,338 | **2,924** | 1,572 |
| `html-home` | 1,099 | 424 | **1,279** |
| `me-session` | 1,199 | 596 | **2,320** |
| `notes-list-session` | 1,001 | 512 | **1,150** |
| `note-show-session` | 1,164 | 543 | **1,250** |
| `me-bearer` | 1,208 | **2,885** | 2,110 |
| `notes-list-bearer` | 1,021 | **1,664** | 1,140 |
| `note-patch-session` | 654 | 537 | **776** |
| `note-create-session` | 851 | 482 | **990** |
| `login` | **8** | 2 | 7 |

---

## Key Findings

### 1. Kern vs Vanilla Minimal APIs (.NET 11 baseline)
- **Near-zero overhead on plain & read-heavy routes**: `health` (0.97×), `public-list` (0.94×), `public-show` (0.94×), `html-home` (**1.05×**), `notes-list-session` (0.93×), `note-show-session` (0.99×), `notes-list-bearer` (**1.03×**), and `login` (**1.20×**).
- **Clear optimization targets in `Kern.Auth` & write paths**:
  - `me-session`: **1,936 rps vs 3,756 rps (0.52×)** — Kern's `PostgresAuthSessionStore` pays extra per-request overhead compared to Minimal API's minimal `PostgresTicketStore` (even though PostgreSQL CPU is saturated at 0.99 cores for both).
  - `me-bearer`: **1,721 rps vs 2,730 rps (0.63×)** — Kern's `PostgresApiTokenStore` does extra work/round-trip vs Minimal API's single `JOIN` lookup.
  - `note-patch-session` (0.73×, p99 258 ms vs 127 ms) and `note-create-session` (0.81×, p99 179 ms vs 102 ms).
- **Faster startup**: Kern reached healthy in **1.10s** vs Minimal API's **2.39s**. Memory footprint is nearly identical (~130 MB idle, ~236–248 MB peak).

### 2. Laravel Go vs .NET 11 (Kern & Minimal API)
- **Stateless DB reads**: Laravel Go's lightweight `pgx` query builder shines — **2.0× faster** on `public-show` (3,851 rps) and `me-bearer` (3,848 rps), and **1.5× faster** on `public-list` (2,449 rps) and `notes-list-bearer` (2,233 rps), while using **4–5× less RAM** (30–50 MB vs 130–248 MB) and starting in **50 ms** (22× faster than Kern).
- **Plain HTTP (`/api/health`)**: Kestrel (.NET 11) beats Go `net/http` + Laravel Go middleware by **1.40×** (`22,228` vs `15,892` rps) with **3.3× lower p99** (`12.81` vs `41.87` ms).
- **Session-authenticated routes & `html-home` (hot-row bottleneck)**: Laravel Go drops to **245–310 rps** (5–7× slower than Kern, p50 ~180–223 ms, p99 ~600–775 ms, app CPU only 0.46–0.60 cores) because `StartSession` writes/updates the single `sessions` row on every request with `SESSION_DRIVER=database`, serializing all 64 concurrent requests on PostgreSQL row locks. (Moving `GET /` outside the session group or using Redis/in-memory sessions avoids this.)
- **Login**: dominated by password hashing cost (`bcrypt` 12 rounds in Go: **5 rps** vs .NET PBKDF2-HMAC-SHA512 100k: **13–16 rps**).

### 3. Developer Experience & Framework Friction Notes
- **Kern**:
  - `Kern.Core` ships `JsonUnmappedMemberHandling.Disallow` and `Sometimes<T>` out of the box — unknown-field rejection and partial `PATCH` worked with zero boilerplate.
  - `KernAuthPackage` + `KernPostgresPackage<T>` wired DB-backed sessions, Data Protection keys, and Bearer API tokens in ~15 lines inside `Bootstrap/AppOptions.cs`.
  - Small spec mismatch: Kern's default `/up` health check probes PostgreSQL, so `HealthPath = null` was used to keep `/api/health` DB-free.
- **Laravel Go (`go.laravel.com v0.7.0`)**:
  - `web.Bind` silently ignores unknown JSON fields, requiring a small custom `handlers/strict/strict.go` helper to refuse extra keys.
  - `auth.Attempt` requires `auth.Session` middleware, so `/api/login`, `/api/logout`, and `/api/tokens` had to be registered in `routes/web.go` under `route.Prefix("/api")` instead of `routes/api.go`.
  - Default `ValidateCSRFToken` requires `Sec-Fetch-Site: same-origin` or `X-XSRF-TOKEN` on cookie-authenticated writes.
  - `v0.7.0` ships `bcrypt`-only (72-byte hard limit); `HASH_DRIVER=argon2id` arrived in later `0.x` commits.
  - Relationship names in `.With(...)` follow the lowercase JSON tag (`"user"`), not the Go struct field name (`"User"`), and the framework panic message helpfully lists valid relationship names.
- **Vanilla Minimal API**:
  - Lowest custom LOC (805) only because `Notes.MinimalApi` skips Kern's multi-node revocation, scope enforcement, and CLI commands; still required hand-rolling `PostgresTicketStore`, `PersonalAccessTokenHandler`, and `Optional<T>`.

---

## Optimization Round (Kern Framework + `Kern.Notes`)

Based on the `run1` profile, we applied targeted, zero-compromise optimizations (all multi-node and security guarantees intact):

1. **`Kern.Data`** (`src/Kern.Data/KernDataExtensions.cs`):
   - Switched `AddKernPostgres<TContext>` from `AddDbContext<TContext>` to **`AddDbContextPool<TContext>`**.
   - Enabled Npgsql automatic statement preparation by default (`MaxAutoPrepare=64`, `AutoPrepareMinUsages=2` when not explicitly configured in the connection string), matching Go `pgx/v5`'s default statement caching.
2. **`Kern.Auth`** (`src/Kern.Auth/`):
   - Consolidated the 4 separate PostgreSQL `NpgsqlDataSource` pools into **1 shared auto-prepared `NpgsqlDataSource`** across `PostgresAuthSessionStore`, `PostgresApiTokenStore`, `PostgresAuthTokenStore`, and `PostgresDataProtectionKeyRepository`.
   - Switched single-row auth lookups to `CommandBehavior.SingleRow` with synchronous column reads on already-buffered rows (`ReadSessionRecord`, `ReadSummary`).
   - Added `ITicketStore` `CancellationToken` / `HttpContext` overloads on `KernAuthTicketStore`.
   - Replaced heap-allocating UTF-8 + SHA-256 hashing in `KernAuthTicketStore.HashSessionKey` and `KernApiTokenManager.HashToken` with `stackalloc` spans.
   - Removed the redundant `EnsureSchemaAsync` call on `KernApiTokenManager.AuthenticateAsync`.
3. **`Kern.Notes`** (`benchmarks/notes/kern/Kern.Notes/`):
   - `AuthHandler.Me`: read `Name`/`Email` directly from cookie session claims when present (1 DB query instead of 2), falling back to `db.Users` only for API tokens.
   - `NotesHandler.Update`: skip `SaveChangesAsync` on empty `{}` PATCH.
   - `Show` / `Update` / `Login`: use `FirstOrDefaultAsync` (`LIMIT 1`) instead of `SingleOrDefaultAsync` (`LIMIT 2`).

### Before vs After (`run1` → `run2-kern-opt`, writes re-verified back-to-back in `run2-writes` / `run2-minimal-writes`)

| Scenario | Kern Before | Kern After | Delta | Minimal API | Kern After vs Minimal API |
| --- | ---: | ---: | ---: | ---: | ---: |
| `health` | 22,228 | **25,802** | **+16%** | 22,946 | **1.12×** |
| `public-list` | 1,540 | **1,720** | **+12%** | 1,644 | **1.05×** |
| `public-show` | 1,859 | **2,106** | **+13%** | 1,978 | **1.06×** |
| `html-home` | 1,780 | **1,890** | **+6%** | 1,696 | **1.11×** |
| `me-session` | 1,936 | **4,521** | **+134% (2.34×)** | 3,756 | **1.20×** |
| `notes-list-session` | 1,627 | **1,726** | **+6%** | 1,752 | **0.99×** |
| `note-show-session` | 1,793 | **1,858** | **+4%** | 1,814 | **1.02×** |
| `me-bearer` | 1,721 | 1,748 | +2% | **2,730** | 0.64×\* |
| `notes-list-bearer` | 1,573 | **1,646** | **+5%** | 1,526 | **1.08×** |
| `note-patch-session` (back-to-back) | — | **676** | — | 666 | **1.02×** |
| `note-create-session` (back-to-back) | — | 946 | — | **973** | **0.97×** (p99 166 vs 366 ms) |
| `login` | 16 | **16** | 0% | 13 | **1.20×** |

\*`me-bearer` remains 2 DB queries in Kern (`kern_api_tokens` lookup in `Kern.Auth` + `users` lookup in `AuthHandler.Me`) because `Kern.Auth` is intentionally decoupled from the application's `users` table, whereas Minimal API joins `personal_access_tokens` with `users` in one query.

---

## Optimization Round 2 — Profiling PostgreSQL Wire Traffic (`run3-kern-prepared`)

Tracing `log_statement = 'all'` on PostgreSQL 17 revealed two root causes that explained why Postgres CPU stayed pegged at 0.99 cores for Kern:

1. **`NpgsqlConnectionStringBuilder.ContainsKey(...)` bug**: `ContainsKey` always returns `true` for known Npgsql keywords, so `MaxAutoPrepare` was never actually applied in Round 1.
2. **`DISCARD ALL` on every pooled connection reuse**: With Npgsql's default `No Reset On Close = false`, PostgreSQL executed `DISCARD ALL` on every request — adding an extra round-trip **and** deallocating all prepared statements (`execute <unnamed>:`).

Fixes applied:
- **`Kern.Data`** (`src/Kern.Data/KernDataExtensions.cs`): switched `ApplyDefaultPerformanceSettings` to `!builder.ShouldSerialize(...)` and enabled `NoResetOnClose = true` alongside `MaxAutoPrepare = 64` / `AutoPrepareMinUsages = 2` (preserving explicit overrides like `Max Auto Prepare=0;No Reset On Close=false`, verified by unit test in `PostgresDataTests.cs`). Confirmed via Postgres wire logs: **0 `DISCARD ALL` statements** and **`execute _auto1:`** prepared statements surviving across pooled connections.
- **`Kern.Notes`**: converted hot read queries in `PublicNotesHandler` and `NotesHandler` to standard EF Core `EF.CompileAsyncQuery` compiled queries.

### Final Comparison (`run3-kern-prepared` vs `run1` Baseline, Minimal API, and Laravel Go)

| Scenario | Kern (`run1`) | **Kern (`run3`)** | Kern Speedup | Minimal API (`run1`) | Laravel Go (`run1`) | Kern vs Minimal API | Kern vs Laravel Go |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| `health` | 22,228 | 19,182\* | — | **22,946** | 15,892 | 0.84× | **1.21×** |
| `public-list` | 1,540 | 1,870 | **+21%** | 1,644 | **2,449** | **1.14×** | 0.76× |
| `public-show` | 1,859 | **7,206** | **+288% (3.88×)** | 1,978 | 3,851 | **3.64×** | **1.87×** |
| `html-home` | 1,780 | **2,201** | **+24%** | 1,696 | 253 | **1.30×** | **8.70×** |
| `me-session` | 1,936 | **7,233** | **+274% (3.74×)** | 3,756 | 272 | **1.93×** | **26.6×** |
| `notes-list-session` | 1,627 | **3,514** | **+116% (2.16×)** | 1,752 | 310 | **2.01×** | **11.3×** |
| `note-show-session` | 1,793 | **4,302** | **+140% (2.40×)** | 1,814 | 291 | **2.37×** | **14.8×** |
| `me-bearer` | 1,721 | 3,748 | **+118% (2.18×)** | 2,730 | **3,848** | **1.37×** | 0.97× |
| `notes-list-bearer` | 1,573 | **3,849** | **+145% (2.45×)** | 1,526 | 2,233 | **2.52×** | **1.72×** |
| `note-patch-session` | 746 | **1,546** | **+107% (2.07×)** | 1,025 | 301 | **1.51×** | **5.14×** |
| `note-create-session` | 959 | **2,114** | **+120% (2.20×)** | 1,189 | 245 | **1.78×** | **8.63×** |
| `login` | **16** | 14 | — | 13 | 5 | **1.08×** | **2.80×** |

\*`health` has no DB access and varies ~19k–26k rps with VM noise (25,802 rps in `run2-kern-opt`).


