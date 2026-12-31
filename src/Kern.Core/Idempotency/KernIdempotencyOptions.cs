using Microsoft.AspNetCore.Http;

namespace Kern.Core.Idempotency;

/// <summary>
/// Configuration options for HTTP <c>Idempotency-Key</c> handling and backing storage.
/// </summary>
public sealed class KernIdempotencyOptions
{
    /// <summary>
    /// PostgreSQL connection string for <c>PostgresIdempotencyStore</c>. When <c>null</c>,
    /// registers <see cref="InMemoryIdempotencyStore"/> for tests and zero-config local development.
    /// </summary>
    public string? PostgresConnectionString { get; set; }

    /// <summary>
    /// Request header carrying the caller-supplied idempotency key.
    /// </summary>
    public string HeaderName { get; set; } = IdempotencyDefaults.HeaderName;

    /// <summary>
    /// Response header set to <c>true</c> when a completed response is replayed.
    /// </summary>
    public string ReplayedHeaderName { get; set; } = IdempotencyDefaults.ReplayedHeaderName;

    /// <summary>
    /// Duration completed responses are retained for replay.
    /// </summary>
    public TimeSpan Ttl { get; set; } = IdempotencyDefaults.DefaultTtl;

    /// <summary>
    /// Lease duration for an in-flight claim so crashed nodes do not strand a key indefinitely.
    /// </summary>
    public TimeSpan InFlightTimeout { get; set; } = IdempotencyDefaults.DefaultInFlightTimeout;

    /// <summary>
    /// Maximum allowed character length of the <c>Idempotency-Key</c> header value.
    /// </summary>
    public int MaxKeyLength { get; set; } = IdempotencyDefaults.MaxKeyLength;

    /// <summary>
    /// Maximum response body size (in bytes) buffered and cached for replay.
    /// Oversized responses still stream to the client and release the in-flight claim.
    /// </summary>
    public int MaxResponseBytes { get; set; } = IdempotencyDefaults.MaxResponseBytes;

    /// <summary>
    /// Maximum request body size (in bytes) read when computing the SHA-256 request hash.
    /// Larger requests are rejected with <c>413 Payload Too Large</c>.
    /// </summary>
    public long MaxRequestBodyBytes { get; set; } = IdempotencyDefaults.MaxRequestBodyBytes;

    /// <summary>
    /// Default requirement applied when <c>.RequireIdempotency()</c> is attached without an explicit override.
    /// Defaults to <c>false</c> so existing callers omitting the header continue to work while callers sending
    /// <c>Idempotency-Key</c> receive full deduplication and replay protection.
    /// </summary>
    public bool RequiredByDefault { get; set; }

    /// <summary>
    /// Allowlist of safe response headers persisted and replayed alongside the response body.
    /// Secret/session headers such as <c>Authorization</c>, <c>Cookie</c>, and <c>Set-Cookie</c>
    /// are always stripped even if added here (Rule 14).
    /// </summary>
    public ISet<string> AllowedResponseHeaders { get; } = new HashSet<string>(
        [
            "Location",
            "ETag",
            "Last-Modified",
            "Content-Location",
            "Content-Language",
            "Content-Disposition",
            "Cache-Control",
            "Vary",
            "X-Request-Id",
            "X-Correlation-Id",
        ],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Optional resolver deriving the logical caller partition (for example, tenant or user ID)
    /// hashed into the storage scope key. When <c>null</c>, authenticated users partition by user ID
    /// and unauthenticated requests share the <c>anon</c> partition.
    /// </summary>
    public Func<HttpContext, string?>? PartitionKeyResolver { get; set; }
}
