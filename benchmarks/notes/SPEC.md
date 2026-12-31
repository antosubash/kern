# Notes — Cross-Framework Comparison App Specification

**Notes** is a small multi-user JSON API with one server-rendered HTML page. It is implemented three times, against
this exact contract, so the implementations can be tested with one shared conformance suite and benchmarked under
identical conditions:

| Directory | Stack | Port |
| --- | --- | --- |
| `kern/` | Kern (.NET 11, this repository) | `5001` |
| `laravel-go/` | Laravel Go (`go.laravel.com`, Go 1.27) | `5002` |
| `minimal-api/` | Vanilla ASP.NET Core Minimal APIs + EF Core (.NET 11) — the .NET baseline | `5003` |

Each implementation must be **idiomatic for its stack**: use the framework's own routing, validation, auth, session,
token, ORM and view features rather than hand-rolling them. The vanilla app uses only what ASP.NET Core / EF Core /
Npgsql provide out of the box plus the minimum glue code needed to meet the contract.

The words MUST / SHOULD / MAY follow RFC 2119.

---

## 1. Data model (PostgreSQL)

Table and column names are fixed because the shared benchmark seed (`bench/seed.sql`) writes to them directly.
Implementations MAY add columns (e.g. Laravel's `email_verified_at`, `remember_token`) as long as they are nullable
or defaulted.

### `users`

| Column | Type | Rules |
| --- | --- | --- |
| `id` | `bigint` identity / `bigserial` | primary key |
| `name` | `varchar(100)` / `text` | not null |
| `email` | `varchar(254)` / `text` | not null, **unique**, stored lower-cased |
| `password` | `text` / `varchar(255)` | not null — framework-default password hash |
| `created_at` | `timestamptz` (or `timestamp`) | not null |
| `updated_at` | `timestamptz` (or `timestamp`) | not null |

### `notes`

| Column | Type | Rules |
| --- | --- | --- |
| `id` | `bigint` identity / `bigserial` | primary key |
| `user_id` | `bigint` | not null, FK → `users(id)` `ON DELETE CASCADE` |
| `title` | `varchar(200)` / `text` | not null |
| `body` | `text` | not null, default `''` |
| `visibility` | `varchar(10)` / `text` | not null, default `'private'`, `CHECK (visibility IN ('public','private'))` |
| `created_at` | `timestamptz` (or `timestamp`) | not null |
| `updated_at` | `timestamptz` (or `timestamp`) | not null |

Indexes (MUST exist): `notes (user_id, id DESC)` and a partial index `notes (id DESC) WHERE visibility = 'public'`.

Sessions, personal access tokens, Data Protection keys, etc. live in whatever tables the framework uses by default.

---

## 2. HTTP contract

All JSON bodies use **snake_case** property names exactly as written below. All list endpoints order by `id DESC`
("newest first") and page with `?page=N` (1-based, default `1`, `per_page` fixed at **20**).

### 2.1 Shapes

```jsonc
// User
{ "id": 1, "name": "Ada", "email": "ada@example.com" }

// Note (owner view)
{ "id": 7, "title": "Hello", "body": "…", "visibility": "private",
  "created_at": "<RFC 3339>", "updated_at": "<RFC 3339>" }

// PublicNote
{ "id": 7, "title": "Hello", "body": "…", "author": { "id": 1, "name": "Ada" },
  "created_at": "<RFC 3339>" }

// Page<T>
{ "data": [T, …], "page": 1, "per_page": 20, "has_more": true }
```

`has_more` is `true` when a further page exists (fetch `per_page + 1` rows; do **not** run a `COUNT(*)`).
Timestamps are RFC 3339 strings (any precision, any offset).

### 2.2 Anonymous endpoints

| Method & path | Success | Notes |
| --- | --- | --- |
| `GET /api/health` | `200 {"status":"ok"}` | No database access. Plain-request baseline. |
| `GET /api/public/notes?page=N` | `200 Page<PublicNote>` | Public notes from all users, with author (single query / join or eager load — no N+1). |
| `GET /api/public/notes/{id}` | `200 PublicNote` | `404` when missing **or private**. |
| `GET /` | `200 text/html` | Server-rendered page, see §2.6. |
| `POST /api/register` | `201 User` | Creates an account. Does **not** sign in. |
| `POST /api/login` | `200 User` + session cookie | Starts a session. |

### 2.3 Authenticated endpoints (session cookie **or** bearer token)

| Method & path | Success | Notes |
| --- | --- | --- |
| `GET /api/me` | `200 User` | |
| `POST /api/logout` | `204` | Ends the session server-side (cookie replay afterwards → `401`). Session cookie only. |
| `POST /api/tokens` | `201 {"token":"<plaintext>"}` | Issues a personal access token for the current user. Session cookie only. |
| `GET /api/notes?page=N` | `200 Page<Note>` | Only the current user's notes. |
| `POST /api/notes` | `201 Note` | |
| `GET /api/notes/{id}` | `200 Note` | `404` if missing **or owned by another user** (never `403` — do not leak existence). |
| `PATCH /api/notes/{id}` | `200 Note` | Partial update; `updated_at` changes. Same `404` rule. |
| `DELETE /api/notes/{id}` | `204` | Same `404` rule. |

Unauthenticated requests to these endpoints MUST get `401` (never a redirect).

### 2.4 Input rules

| Endpoint | Field | Rules |
| --- | --- | --- |
| register | `name` | required string, 1–100 chars (after trim) |
| register | `email` | required, valid email, ≤ 254 chars, unique (case-insensitive), stored lower-cased |
| register | `password` | required string, 8–128 chars |
| login | `email`, `password` | required strings; `email` is matched case-insensitively |
| tokens | `name` | required string, 1–100 chars |
| notes create | `title` | required string, 1–200 chars (after trim) |
| notes create | `body` | optional string, ≤ 10 000 chars, default `""` |
| notes create | `visibility` | optional, `"public"` or `"private"`, default `"private"` |
| notes patch | any subset of `title`, `body`, `visibility` | Only present fields are validated and written, with the create rules. An explicit `null` or `""` `title` is invalid. `{}` is a valid no-op (still `200`). |
| list endpoints | `page` query | optional integer, `1 ≤ page ≤ 10000`; anything else is invalid |
| `{id}` route values | | Non-numeric ids → `404` (or `400`). |

Failure responses (the conformance suite accepts either listed status so each framework can keep its convention):

| Situation | Status |
| --- | --- |
| Field validation failure | `400` or `422`, JSON body containing an `errors` object whose keys include the failing field name (matched case-insensitively). |
| Unknown JSON field, wrong JSON type, malformed JSON, missing/non-object body | `400` or `422` (body unspecified). Unknown fields MUST be refused, never silently ignored. |
| Bad login credentials | `401` or `422`. The response MUST NOT reveal whether the email exists. |
| Duplicate email on register | `400`/`409`/`422`. |
| Missing / invalid / revoked credentials on an authenticated endpoint | `401` |

### 2.5 Authentication & sessions

- **Sessions**: server-side, stored in **PostgreSQL**, identified by an `HttpOnly`, `SameSite=Lax` cookie
  (`Secure` off because benchmarks run over plain HTTP). Session lifetime ≥ 2 hours. A new session id MUST be issued
  on login (session-fixation protection). Logout MUST invalidate the session in the database.
- **Bearer tokens**: `POST /api/tokens` issues a framework-native personal access token. It is stored **hashed** in
  PostgreSQL and accepted on every authenticated endpoint via `Authorization: Bearer <token>`.
- **Passwords**: framework-default password hashing (Laravel Go: bcrypt; Kern / vanilla: ASP.NET Core Identity
  `PasswordHasher` or whatever Kern ships). Record the algorithm and cost in the app README — login benchmarks are
  dominated by it.
- **Login throttling**: out of scope. If the framework's idiomatic login API throttles by default, keep it but allow
  the limit to be raised for benchmarks with the `LOGIN_THROTTLE_PER_MINUTE` environment variable, and document it.
- **CSRF**: use the framework's default posture for cookie-authenticated JSON APIs and document it in the app README.
- Never log or echo passwords, session ids or tokens.

### 2.6 `GET /` — server-rendered HTML

- `Content-Type: text/html; charset=utf-8`, starts with `<!DOCTYPE html>` (case-insensitive).
- `<title>Notes</title>`, an `<h1>` containing `Latest public notes`.
- An `<ul id="notes">` with one `<li>` per note for the latest **20** public notes (same query as
  `/api/public/notes?page=1`). Each `<li>` contains the note title and the author name, both **HTML-escaped**
  (e.g. `<b>` → `&lt;b&gt;`).
- Rendered with the stack's native view technology: Kern → Blazor SSR `RazorComponentResult`; Laravel Go → its
  view/template engine; vanilla → `RazorComponentResult`. No JavaScript, no external assets.

---

## 3. Operational contract (used by the harness)

Every implementation directory MUST contain these executable scripts (bash, `set -euo pipefail`, runnable from any
working directory):

| Script | Does |
| --- | --- |
| `build.sh` | Produces an optimized release artifact (`dotnet publish -c Release`, `go build`). |
| `migrate.sh` | Creates/updates the schema (idempotent) in the database described by the env vars below. |
| `start.sh` | `exec`s the release server (so the PID is the server) listening on `0.0.0.0:$PORT`. |
| `test.sh` | Runs the implementation's own test suite (see §4). |

Environment provided by the harness:

| Variable | Example |
| --- | --- |
| `PG_HOST`, `PG_PORT`, `PG_USER`, `PG_PASSWORD`, `PG_DATABASE` | `127.0.0.1`, `5432`, `postgres`, `postgres`, `notes_kern` |
| `PORT` | `5001` |
| `LOGIN_THROTTLE_PER_MINUTE` | `1000000` (benchmarks only) |

Production-like runtime settings MUST be applied by `start.sh`: release build, no request logging (log level
warning or higher), no tracing/telemetry export, no dev exception pages, HTTP/1.1 on plain HTTP. The maximum DB pool
size SHOULD be **32** connections where the stack allows configuring it (record the effective value in the README).

---

## 4. Tests

1. **Native test suite** (`test.sh`): written in the stack's idiomatic test framework (Go `testing` +
   `laraveltest`; xUnit v3 + `WebApplicationFactory` for the .NET apps) against a real PostgreSQL database
   (isolated per test run). MUST cover, at minimum:
   - Anonymous: health, public list (pagination, `has_more`, private notes excluded, author included), public
     show (`404` for private/missing), HTML page (escaping), register (good, duplicate, each invalid field, unknown
     field), login (good, bad password, unknown email, invalid body).
   - Authenticated (session): me, logout (+ replay → `401`), notes CRUD, pagination, ownership isolation (`404` for
     another user's note on show/patch/delete), partial `PATCH` (omitted fields untouched, `null`/blank title
     rejected, unknown field rejected), validation bounds (too long title/body, bad visibility, bad page).
   - Authenticated (bearer): issue token, use it for notes, invalid token → `401`.
   - Every authenticated endpoint returns `401` without credentials.
2. **Shared conformance suite** (`conformance/`): black-box HTTP tests run against each live server. All three
   implementations MUST pass it unchanged.

---

## 5. Benchmark protocol (summary — see `bench/README.md`)

- Same machine, same PostgreSQL 17 container, fresh database per implementation, identical seed data
  (`bench/seed.sql`: 1 benchmark user with 50 notes + 200 users × 25 public notes).
- CPU isolation with `taskset`/`--cpuset-cpus`: app server, PostgreSQL and load generator (`oha`) on separate cores.
- Each scenario: warm-up, then a fixed-duration run at fixed concurrency; record requests/s, p50/p99 latency,
  error rate, and server peak RSS.
- Scenarios cover anonymous (health, public list, public show, HTML page), session-authenticated (me, list, show,
  create, patch), bearer-authenticated (list), and login.
