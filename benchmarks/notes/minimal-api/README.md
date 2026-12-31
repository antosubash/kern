# Notes — Vanilla ASP.NET Core Minimal APIs (.NET 11)

Baseline .NET implementation of [`../SPEC.md`](../SPEC.md) with zero Kern dependencies.

## Running

```bash
export PG_HOST=127.0.0.1 PG_PORT=5432 PG_USER=postgres PG_PASSWORD=postgres PG_DATABASE=notes_minimal_dev PORT=5003
./build.sh
./migrate.sh
./start.sh
```

Run tests:

```bash
./test.sh
```

## Implementation notes

- **Password hashing**: ASP.NET Core Identity `PasswordHasher<User>` (PBKDF2 with HMAC-SHA512, 100,000 iterations by default in .NET 11).
- **Sessions**: PostgreSQL-backed `ITicketStore` (`Auth/PostgresTicketStore.cs`, storing SHA-256 hashes of opaque keys) + Data Protection keys persisted to PostgreSQL via `Microsoft.AspNetCore.DataProtection.EntityFrameworkCore`.
- **Bearer tokens**: custom `AuthenticationHandler` (`Auth/PersonalAccessTokenHandler.cs`) validating SHA-256 hashes in `personal_access_tokens`.
- **CSRF posture**: `HttpOnly`, `SameSite=Lax` cookie authentication; no antiforgery middleware on `/api/*`.
- **Connection pool**: `Maximum Pool Size=32` (configured in `start.sh` / `migrate.sh`).
- **Strict JSON**: `JsonUnmappedMemberHandling.Disallow` + `JsonNamingPolicy.SnakeCaseLower`.
- **Partial `PATCH`**: small custom `Optional<T>` + `OptionalJsonConverterFactory` in `Contracts/Contracts.cs`.
- **HTML rendering**: Blazor SSR via `RazorComponentResult<HomePage>` (auto-escaping, zero JavaScript).
