# Notes — Laravel Go (Go 1.27)

Idiomatic Laravel Go (`go.laravel.com v0.7.0`) implementation of [`../SPEC.md`](../SPEC.md).

## Running

```bash
export PG_HOST=127.0.0.1 PG_PORT=5432 PG_USER=postgres PG_PASSWORD=postgres PG_DATABASE=notes_laravel_dev PORT=5002
./build.sh
./migrate.sh
./start.sh
```

Run tests:

```bash
./test.sh
```

## Implementation notes

- **Password hashing**: bcrypt via `go.laravel.com/hash` (`BCRYPT_ROUNDS=12`, `$2y$12$...`). Note that `go.laravel.com v0.7.0` (the version pinned by the official `laravel/go` skeleton) is bcrypt-only and enforces a 72-byte password limit (`hash.ErrTooLong`), so `conformance.py`'s `test_register_boundaries_accepted` (128-character password) fails with `422`. Newer `go-framework` `0.x` commits add `HASH_DRIVER=argon2id`.
- **Sessions & tokens**: PostgreSQL-backed sessions (`SESSION_DRIVER=database`, `auth.Session[models.User]{}`), `m.StatefulAPI = true`, and personal access tokens (`m.Tokens = true`). `/api/login`, `/api/logout`, and `/api/tokens` live on `routes/web.go` under `route.Prefix("/api")` because `auth.Attempt` requires `auth.Session` middleware.
- **CSRF posture**: Laravel Go's default `ValidateCSRFToken` stays enabled on cookie-authenticated writes. Requests pass CSRF with `Sec-Fetch-Site: same-origin` or by echoing the `XSRF-TOKEN` cookie in `X-XSRF-TOKEN`. Bearer requests bypass CSRF.
- **Connection pool**: `DB_MAX_CONNECTIONS=32` (configured in `start.sh` / `migrate.sh`).
- **Strict JSON**: Laravel Go's `web.Bind` silently ignores unknown JSON fields by default, so `handlers/strict/strict.go` inspects the raw JSON object before `r.Validate` runs to reject malformed, non-object, and unknown-field payloads with `400 Bad Request`.
- **Partial `PATCH`**: uses `validation.Sometimes[T]` (`handlers/notes/notes.go`).
- **Login throttling**: uses `auth.AttemptThrottled` reading `LOGIN_THROTTLE_PER_MINUTE` (default `5`), with `CACHE_STORE=memory`.
- **HTML rendering**: Go `html/template` via `web.View("home", data)` (auto-escaping, zero JavaScript).
- **Session middleware on `GET /`**: because `GET /` lives in the idiomatic `web` group with `auth.Session`, Laravel Go reads/writes a session row on `GET /`.
