namespace Kern.Core.Idempotency;

/// <summary>
/// Outcome of an atomic claim attempt against an <see cref="IIdempotencyStore"/>.
/// </summary>
public enum IdempotencyClaimState
{
    Claimed = 0,
    InProgress = 1,
    Completed = 2,
    HashMismatch = 3,
}

/// <summary>
/// Stored HTTP response payload replayed for duplicate requests sharing the same idempotency scope and request hash.
/// Excludes sensitive headers and omits payload contents from <see cref="ToString"/> (Rule 14).
/// </summary>
#pragma warning disable CA1819 // Store implementations defensively clone Body; byte[] matches Npgsql/Redis binary APIs without extra copies.
public sealed record IdempotencyRecord(
    int StatusCode,
    string? ContentType,
    IReadOnlyDictionary<string, string[]> Headers,
    byte[] Body)
{
    public override string ToString() =>
        $"IdempotencyRecord {{ StatusCode = {StatusCode}, HeaderCount = {Headers.Count}, BodyBytes = {Body.Length} }}";
}
#pragma warning restore CA1819

/// <summary>
/// Result returned by <see cref="IIdempotencyStore.TryClaimAsync"/>.
/// </summary>
public sealed record IdempotencyClaimResult(
    IdempotencyClaimState State,
    Guid OwnerToken,
    IdempotencyRecord? Response = null)
{
    public static IdempotencyClaimResult Claimed(Guid ownerToken) =>
        new(IdempotencyClaimState.Claimed, ownerToken);

    public static IdempotencyClaimResult InProgress() =>
        new(IdempotencyClaimState.InProgress, Guid.Empty);

    public static IdempotencyClaimResult HashMismatch() =>
        new(IdempotencyClaimState.HashMismatch, Guid.Empty);

    public static IdempotencyClaimResult Completed(IdempotencyRecord response)
    {
        ArgumentNullException.ThrowIfNull(response);
        return new(IdempotencyClaimState.Completed, Guid.Empty, response);
    }
}

/// <summary>
/// Shared defaults and safety limits for HTTP idempotency handling.
/// </summary>
public static class IdempotencyDefaults
{
    public const string HeaderName = "Idempotency-Key";
    public const string ReplayedHeaderName = "Idempotency-Replayed";
    public const int MaxKeyLength = 255;
    public const int AbsoluteMaxKeyLength = 512;
    public const int MaxResponseBytes = 1_048_576;
    public const int AbsoluteMaxResponseBytes = 16_777_216;
    public const long MaxRequestBodyBytes = 10_485_760;
    public const long AbsoluteMaxRequestBodyBytes = 104_857_600;
    public const int TelemetryHashPrefixLength = 16;

    public static readonly TimeSpan DefaultTtl = TimeSpan.FromHours(24);
    public static readonly TimeSpan MaxTtl = TimeSpan.FromDays(7);
    public static readonly TimeSpan DefaultInFlightTimeout = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan MaxInFlightTimeout = TimeSpan.FromMinutes(30);
}
