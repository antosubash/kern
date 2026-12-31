# Signed URLs & Temporary Action Links (`Kern.Core.Signing`)

Kern provides general-purpose, tamper-evident, time-limited signed URLs for unsubscribe links, temporary shareable resources, invitations, and single-use action links — multi-node safe by default with zero extra packages.

## Wiring

Register `KernSigningPackage` in `Bootstrap/AppOptions.cs`:

```csharp
// Zero-config mode: derives authenticated signatures from ASP.NET Core Data Protection
// (automatically multi-node when backed by PostgreSQL kern_data_protection_keys).
options.Packages.Add(new KernSigningPackage());
```

For compact 43-character HMAC-SHA256 signatures and explicit key rotation:

```csharp
options.Packages.Add(new KernSigningPackage(signing =>
{
    signing.SigningKeys["v2"] = Environment.GetEnvironmentVariable("URL_SIGNING_KEY_V2")!;
    signing.SigningKeys["v1"] = Environment.GetEnvironmentVariable("URL_SIGNING_KEY_V1")!;
    signing.ActiveKeyId = "v2";
    signing.DefaultLifetime = TimeSpan.FromMinutes(15);
}));
```

## Generating & Protecting Signed Routes

```csharp
// Sign a temporary URL
string url = urlSigner.SignPath(
    "/api/tasks/42/shared",
    lifetime: TimeSpan.FromMinutes(15));

// Protect the Minimal API endpoint
routes.MapGet("/tasks/{id:int}/shared", handler)
    .RequireValidSignature();

// Or require single-use replay protection (backed by IIdempotencyStore: PostgreSQL or Redis)
routes.MapPost("/invitations/{id:guid}/accept", handler)
    .RequireValidSignature(singleUse: true);
```

## Security Guarantees

- **Canonical signing:** Signs `METHOD\nPATH\nSORTED_CANONICAL_QUERY\nEXPIRES_UNIX`. Query reordering never breaks valid URLs, while modifying any path, HTTP method, expiration, or query parameter invalidates the signature.
- **Constant-time verification:** Uses `CryptographicOperations.FixedTimeEquals` and never leaks raw signatures, keys, or internal failure details in HTTP `403` responses (Rule 14).
- **Multi-node single-use:** `singleUse: true` atomically claims the SHA-256 digest of the signature in `IIdempotencyStore` (PostgreSQL or Redis) and fails loudly if no store is registered (Rules 9 & 11).
