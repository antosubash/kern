# Object & File Storage (`Kern.Storage`)

`Kern.Storage` provides a multi-node safe object and file storage abstraction (`IKernStorage`) with pluggable drivers, streaming uploads/downloads, time-limited signed URLs, strict security defaults, OpenTelemetry diagnostics, and CLI inspection commands.

## Multi-node by default

Web nodes are stateless and must not store durable user uploads on local disk in production. `Kern.Storage` ships three drivers behind one shared `IKernStorage` contract:

| Driver | Class | When to use |
| --- | --- | --- |
| `s3` | `S3Storage` | Production and multi-node staging (AWS S3, Cloudflare R2, MinIO, DigitalOcean Spaces, or any S3-compatible endpoint) |
| `local` | `LocalFileStorage` | Zero-config single-machine local development (canonical path-traversal guards, symlink checks, atomic writes) |
| `in-memory` | `InMemoryStorage` | Deterministic unit and integration tests (default when neither S3 nor local root is configured) |

## Wiring in `Bootstrap/AppOptions.cs`

Register `KernStoragePackage` once in `Bootstrap/AppOptions.cs`:

```csharp
using Kern.Storage;

options.Packages.Add(new KernStoragePackage(storage =>
{
    storage.KeyPrefix = "myapp";
    storage.MaxUploadBytes = 10L * 1024 * 1024; // 10 MiB

    string? bucket = Environment.GetEnvironmentVariable("STORAGE_S3_BUCKET");
    if (!string.IsNullOrWhiteSpace(bucket))
    {
        storage.UseS3(s3 =>
        {
            s3.Bucket = bucket;
            s3.Region = Environment.GetEnvironmentVariable("STORAGE_S3_REGION") ?? "us-east-1";

            string? endpoint = Environment.GetEnvironmentVariable("STORAGE_S3_ENDPOINT");
            if (!string.IsNullOrWhiteSpace(endpoint))
            {
                s3.ServiceUrl = new Uri(endpoint, UriKind.Absolute);
                s3.ForcePathStyle = true;
            }

            s3.AccessKeyId = Environment.GetEnvironmentVariable("STORAGE_S3_ACCESS_KEY");
            s3.SecretAccessKey = Environment.GetEnvironmentVariable("STORAGE_S3_SECRET_KEY");
        });
    }
    else
    {
        storage.UseLocal(Path.Combine(AppContext.BaseDirectory, ".storage"));
    }
}));
```

All configuration problems are collected and reported together before the first HTTP request via `KernStorageValidator`.

## Streaming uploads, downloads, and signed URLs

Inject `IKernStorage` into Minimal API endpoints, jobs, or workflows:

```csharp
// Upload a stream
StorageObjectMetadata meta = await storage.PutAsync(
    "invoices/2026/inv-1001.pdf",
    fileStream,
    new StoragePutOptions
    {
        ContentType = "application/pdf",
        ContentLength = fileLength,
        CustomMetadata = new Dictionary<string, string> { ["tenant"] = tenantId },
    },
    cancellationToken);

// Generate a time-limited signed download URL
StorageSignedUrl downloadUrl = await storage.CreateSignedDownloadUrlAsync(
    meta.Key,
    new StorageSignedUrlOptions
    {
        ExpiresIn = TimeSpan.FromMinutes(10),
        DownloadFileName = "inv-1001.pdf",
    },
    cancellationToken);

// Stream an object directly
await using StorageObject? obj = await storage.GetAsync(meta.Key, cancellationToken);
if (obj is not null)
{
    // Read from obj.Content
}

// Delete an object
bool deleted = await storage.DeleteAsync(meta.Key, cancellationToken);
```

## Security defaults

- **Path safety:** Keys reject `..`, `.`, leading/trailing `/`, empty segments (`//`), backslashes (`\`), null bytes, control characters, and query/fragment characters. `LocalFileStorage` additionally verifies canonical paths under the configured root and rejects symlinks.
- **Upload size limits:** `MaxUploadBytes` (default `10 MiB`) is enforced up front on declared/seekable lengths and dynamically during streaming for non-seekable streams.
- **Content-Type allowlist:** `AllowedContentTypes` defaults to safe non-executable types (`application/octet-stream`, `application/json`, `application/pdf`, `text/plain`, `text/csv`, `image/png`, `image/jpeg`, `image/webp`, `image/gif`). Dangerous types such as `text/html` or `image/svg+xml` are rejected unless explicitly added.
- **Secret and token redaction (Rule 14):**
  - `StorageSignedUrl.ToString()` strips query strings and signature tokens.
  - `KernDiagnostics.StorageSource` (`Kern.Storage`) and `KernDiagnostics.StorageMeter` (`kern.storage.operations`, `kern.storage.bytes`) emit only `kern.storage.driver`, `kern.storage.operation`, and `kern.storage.outcome` tags — never object keys, credentials, or URLs.
  - `KernStorageHealthCheck` and `storage:check` never expose raw provider exception messages or credentials.

## CLI commands

Inspect configuration and verify connectivity from the app binary or `kern`:

```bash
dotnet run --project samples/Kern.Playground -- storage:info
dotnet run --project samples/Kern.Playground -- storage:check
```

## Testing

Use `InMemoryStorage` (the zero-config default) in unit and integration tests with `FakeTimeProvider` to verify signed URL expiration deterministically. All drivers pass the shared `StorageContractTests` suite.
