using System.Security.Cryptography;
using System.Text;

namespace Kern.Core.Locks;

/// <summary>
/// Result of an atomic acquire or renew attempt against an <see cref="ILockStore"/>.
/// </summary>
public sealed record LockAcquireResult(bool Acquired, long FencingToken, DateTimeOffset ExpiresAt);

/// <summary>
/// Redacted summary of an active distributed lock. Raw lock names are omitted so
/// CLI output, diagnostics, and admin screens never leak sensitive identifiers (Rule 14).
/// </summary>
public sealed record LockSummary(
    string NameHash,
    Guid OwnerToken,
    long FencingToken,
    DateTimeOffset AcquiredAt,
    DateTimeOffset ExpiresAt);

/// <summary>
/// Thrown by <see cref="IKernLock.AcquireAsync"/> when a lock cannot be acquired before the wait deadline.
/// Inherits from <see cref="TimeoutException"/> and never echoes raw lock names (Rule 14).
/// </summary>
public sealed class KernLockContentionException : TimeoutException
{
    public KernLockContentionException()
        : base("Could not acquire the requested distributed lock within the wait timeout.")
    {
        NameHash = string.Empty;
    }

    public KernLockContentionException(string message)
        : base(message)
    {
        NameHash = string.Empty;
    }

    public KernLockContentionException(string message, Exception innerException)
        : base(message, innerException)
    {
        NameHash = string.Empty;
    }

    public KernLockContentionException(string nameHash, TimeSpan wait)
        : base($"Could not acquire distributed lock '{nameHash}' within {wait.TotalMilliseconds:F0} ms.")
    {
        ArgumentNullException.ThrowIfNull(nameHash);
        NameHash = nameHash;
        Wait = wait;
    }

    public string NameHash { get; }

    public TimeSpan Wait { get; }
}

/// <summary>
/// Shared validation bounds and SHA-256 hashing helpers for distributed locks.
/// Exception messages never echo raw lock names (Rule 14).
/// </summary>
public static class KernLockValidation
{
    public const int MaxNameLength = 200;
    public const int MaxListLimit = 1000;
    public const int TelemetryHashPrefixLength = 16;

    public static readonly TimeSpan MaxTtl = TimeSpan.FromHours(24);
    public static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(5);

    public static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Lock name must not be null, empty, or whitespace.", nameof(name));
        }

        if (name.Length > MaxNameLength)
        {
            throw new ArgumentException($"Lock name length must not exceed {MaxNameLength} characters.", nameof(name));
        }

        foreach (char ch in name)
        {
            if (char.IsControl(ch))
            {
                throw new ArgumentException("Lock name must not contain control or null characters.", nameof(name));
            }
        }
    }

    public static void ValidateTtl(TimeSpan ttl)
    {
        if (ttl <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ttl), "Lock TTL must be greater than zero.");
        }

        if (ttl > MaxTtl)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ttl),
                $"Lock TTL must not exceed {MaxTtl.TotalHours:F0} hours.");
        }
    }

    public static void ValidateWait(TimeSpan wait)
    {
        if (wait < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(wait), "Lock wait timeout must not be negative.");
        }

        if (wait > MaxWait)
        {
            throw new ArgumentOutOfRangeException(
                nameof(wait),
                $"Lock wait timeout must not exceed {MaxWait.TotalMinutes:F0} minutes.");
        }
    }

    public static void ValidateLimit(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, MaxListLimit);
    }

    /// <summary>
    /// Computes the full lowercase hex SHA-256 hash of a lock name for storage keys and summaries.
    /// </summary>
    public static string ComputeNameHash(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(name));
        return Convert.ToHexStringLower(hash);
    }

    /// <summary>
    /// Computes the truncated SHA-256 hex prefix emitted in traces and metrics (Rule 14).
    /// </summary>
    public static string ComputeTelemetryHash(string name) =>
        ComputeNameHash(name)[..TelemetryHashPrefixLength];
}
