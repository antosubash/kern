# Notes — Kern (.NET 11)

Idiomatic Kern implementation of [`../SPEC.md`](../SPEC.md).

## Running

```bash
export PG_HOST=127.0.0.1 PG_PORT=5432 PG_USER=postgres PG_PASSWORD=postgres PG_DATABASE=notes_kern_dev PORT=5001
./build.sh
./migrate.sh
./start.sh
```

Run tests:

```bash
./test.sh
```

## Implementation notes

- **Wiring**: single-file `Kern.Notes/Bootstrap/AppOptions.cs` registering `KernPostgresPackage<NotesDbContext>` and `KernAuthPackage` (PostgreSQL `IAuthSessionStore`, `IApiTokenStore`, and Data Protection `IXmlRepository`).
- **Password hashing**: ASP.NET Core Identity `PasswordHasher<User>` (PBKDF2 with HMAC-SHA512, 100,000 iterations by default in .NET 11).
- **CSRF posture**: Kern.Auth issues `HttpOnly`, `SameSite=Lax` opaque session cookies with server-side SHA-256-hashed sessions in PostgreSQL. No CSRF middleware is applied to `/api/*` by default.
- **Connection pool**: `Maximum Pool Size=32` (configured in `start.sh` / `migrate.sh`).
- **Strict JSON**: `JsonUnmappedMemberHandling.Disallow` is enabled by default in `Kern.Core`, so unknown JSON fields are rejected with `400 Bad Request` with zero app code.
- **Partial `PATCH`**: uses `Kern.Core.Sometimes<T>` (`PatchNoteRequest`).
- **HTML rendering**: Blazor SSR via `RazorComponentResult<HomePage>` (auto-escaping, zero JavaScript).
- **Health endpoint**: `HealthPath = null` on `KernOptions` because `/api/health` in the spec must not query the database, whereas Kern's default `/up` runs registered health checks including PostgreSQL.
