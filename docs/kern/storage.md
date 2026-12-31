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

## Typed multipart uploads and validation

Use `KernUploadBinder` with `KernUploadPolicy` for proxied `multipart/form-data` endpoints (both Inertia `useForm` forms and zero-JS Blazor SSR forms):

```csharp
KernUploadPolicy policy = KernUploadPolicy.CreateDefault(storageOptions);
policy.MaxFiles = 1;
policy.AllowedFormFields.Add("taskId");

UploadBindingResult binding = await KernUploadBinder.BindAndValidateMultipartAsync(
    request,
    storageOptions,
    policy,
    cancellationToken);

if (!binding.IsValid)
{
    return KernUploadBinder.ToValidationProblem(binding);
}

ValidatedUploadFile file = binding.Files[0];
string objectKey = KernUploadBinder.BuildSafeObjectKey(file.SafeFileName, Guid.CreateVersion7(), "tasks/1");

await using Stream stream = file.File.OpenReadStream();
StorageObjectMetadata meta = await storage.PutAsync(
    objectKey,
    stream,
    new StoragePutOptions { ContentType = file.ContentType, ContentLength = file.Size },
    cancellationToken);
```

By default `KernUploadBinder`:

- Rejects **unknown** multipart form fields and unknown file field names (Rule 11). Allows ASP.NET Core's `__RequestVerificationToken` field when `AllowAntiforgeryTokenField` is `true` (default) so Blazor SSR forms keep CSRF protection.
- Validates filenames strictly against path traversal (`../`, `/`, `\`, null bytes, control chars, `.` / `..`, overlong names) instead of silently stripping segments.
- Reuses `KernStorageValidator` for `MaxUploadBytes` and `AllowedContentTypes`, cross-checks safe file extensions against MIME types (preventing `application/octet-stream` spoofing of known extensions), and inspects up to 64 leading bytes (`UploadMagicBytes`) for PNG, JPEG, GIF, WebP, PDF, JSON, plain text, and CSV.
- Never echoes raw client filenames, file contents, or signed upload URLs in error messages or telemetry (Rule 14).

## Direct presigned uploads, confirm, and orphan cleanup

For large browser-to-bucket uploads, inject `IKernUploadCoordinator` (backed by `IPendingUploadStore` — `PostgresPendingUploadStore` with table `kern_pending_uploads` and advisory lock `739182657` when `KernStorageOptions.PostgresConnectionString` is set, or `InMemoryPendingUploadStore` for tests/dev):

```csharp
// 1. Issue a presigned upload URL and persist the pending record
PresignUploadResult presigned = await coordinator.CreatePresignedUploadAsync(
    new PresignUploadRequest(
        FileName: "diagram.png",
        ContentType: "image/png",
        Size: declaredSize,
        KeyPrefix: "tasks/42",
        OwnerId: userId),
    policy,
    cancellationToken);

// 2. Client PUTs the bytes directly to presigned.UploadUrl.Url

// 3. Confirm existence, declared size, Content-Type, and magic bytes
UploadConfirmationResult confirmation = await coordinator.ConfirmUploadAsync(
    presigned.UploadId,
    policy,
    expectedOwnerId: userId,
    cancellationToken);
```

- Missing objects return HTTP `400` without consuming the pending record so retries before expiry still succeed.
- Size, Content-Type, or magic-byte mismatches mark the record `Rejected`, delete the mismatched object from `IKernStorage`, and return HTTP `400`.
- Wrong-owner confirmations return HTTP `404` without revealing whether the upload ID exists.
- Double confirmation returns HTTP `409`; expired pending uploads return HTTP `410` and clean up any leftover object.
- `PresignUploadResult.ToString()` redacts query strings and signature tokens (Rule 14).

### Scheduling orphan cleanup

`Kern.Storage.Uploads` provides `OrphanUploadCleanupJob` (`kern.storage.cleanup-orphans`) along with `RegisterOrphanUploadCleanup` and `ScheduleOrphanUploadCleanup` extensions on `KernJobsOptions`. Keeping registration explicit ensures standalone `KernStoragePackage` apps do not require `KernJobsPackage`. Schedule it in `Bootstrap/AppOptions.cs` so expired unconfirmed uploads are claimed atomically with `FOR UPDATE SKIP LOCKED` across nodes and deleted from storage:

```csharp
jobs.ScheduleOrphanUploadCleanup(
    name: "myapp.storage-orphan-cleanup",
    cronExpression: "15 * * * *",
    timeZone: "UTC");
```

## Inertia `useForm` and zero-JS Blazor SSR examples

See `samples/Kern.Playground/Routes/AttachmentRoutes.cs` for a complete reference implementation supporting:

- `/attachments` — Inertia v3 `useForm` multipart uploads (`forceFormData: true`, progress bar) and direct presign → PUT → confirm uploads typed via `[KernProps]` (`AttachmentsPageProps` in `kern.generated.d.ts`).
- `/ssr/attachments` — Zero-JS Blazor SSR multipart form (`SsrAttachmentsPage.razor`) built on shared Rule 16 `/vendor/kern-ui/kern-ui.css` tokens and explicit `IAntiforgery` validation.

## CLI commands

Inspect configuration and verify connectivity from the app binary or `kern`:

```bash
dotnet run --project samples/Kern.Playground -- storage:info
dotnet run --project samples/Kern.Playground -- storage:check
```

## Testing

Use `InMemoryStorage` and `InMemoryPendingUploadStore` (the zero-config defaults) in unit and integration tests with `FakeTimeProvider` to verify signed URL expiration, confirm mismatches, and orphan cleanup deterministically. All drivers pass the shared `StorageContractTests` and `PendingUploadStoreContractTests` suites.
