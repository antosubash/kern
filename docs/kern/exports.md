# Safe Streaming Data Exports (CSV & NDJSON)

Kern provides constant-memory `IAsyncEnumerable<T>` streaming exports for CSV and NDJSON with zero extra NuGet packages, spreadsheet formula-injection neutralization by default, and explicit compile-time column allowlists (Rule 14).

## Streaming HTTP Responses

```csharp
KernExportColumn<TaskItem>[] columns =
[
    new("Id", static t => t.Id.ToString(CultureInfo.InvariantCulture)),
    new("Title", static t => t.Title),
    new("Done", static t => t.Done ? "true" : "false"),
];

routes.MapGet("/tasks/export.csv", (ITaskRepository repo, CancellationToken ct) =>
    KernExportResults.Csv(repo.StreamAllAsync(ct), columns, "tasks.csv"));

routes.MapGet("/tasks/export.ndjson", (ITaskRepository repo, CancellationToken ct) =>
    KernExportResults.Ndjson(repo.StreamAllAsync(ct), "tasks.ndjson"));
```

## Background Exports to `IKernStorage`

For very large datasets, stream on a `Kern.Jobs` worker node into `IKernStorage` (via a `DeleteOnClose` temp file so worker RAM stays flat) and return a time-limited signed download URL:

```csharp
StoredExportResult result = await storage.ExportCsvToStorageAsync(
    $"exports/tasks-{runId}.csv",
    rows,
    columns,
    signedUrlLifetime: TimeSpan.FromMinutes(30),
    cancellationToken: ct);
```

## Security Guarantees

- **CSV formula-injection neutralization (`NeutralizeFormulas = true`):** Leading `=`, `+`, `-`, `@`, `\t`, and `\r` characters are prefixed with `'` and quoted per RFC 4180.
- **Compile-time column allowlists:** `KernExportColumn<T>` requires explicit column selectors instead of reflection over entity properties, preventing accidental PII/secret leaks (Rule 14).
- **Safe download headers:** Sets `Content-Disposition: attachment`, `X-Content-Type-Options: nosniff`, and `Cache-Control: no-store`, and rejects filenames containing path separators, quotes, or control characters.
