using System.Diagnostics;
using System.Security.Cryptography;
using Kern.Core.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Kern.Core.Locks;

/// <summary>
/// Default <see cref="IKernLock"/> implementation over an <see cref="ILockStore"/> with strict
/// input validation, jittered async wait polling, idempotent leases, and SHA-256 hashed telemetry (Rule 14).
/// </summary>
public sealed partial class KernLockManager : IKernLock
{
    private const int _basePollDelayMs = 25;
    private const int _maxPollDelayMs = 250;

    private readonly ILockStore _store;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<KernLockManager> _logger;

    public KernLockManager(ILockStore store, TimeProvider timeProvider)
        : this(store, timeProvider, NullLogger<KernLockManager>.Instance)
    {
    }

    public KernLockManager(ILockStore store, TimeProvider timeProvider, ILogger<KernLockManager> logger)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _store = store;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task<IKernLockLease?> TryAcquireAsync(
        string name,
        TimeSpan ttl,
        TimeSpan wait = default,
        CancellationToken cancellationToken = default)
    {
        KernLockValidation.ValidateName(name);
        KernLockValidation.ValidateTtl(ttl);
        KernLockValidation.ValidateWait(wait);

        string telemetryHash = KernLockValidation.ComputeTelemetryHash(name);
        Guid ownerToken = Guid.NewGuid();
        long startTimestamp = _timeProvider.GetTimestamp();
        int delayMs = _basePollDelayMs;

        using Activity? activity = KernDiagnostics.LocksSource.StartActivity("kern.lock.acquire");
        activity?.SetTag("kern.lock.operation", "acquire");
        activity?.SetTag("kern.lock.name_hash", telemetryHash);
        activity?.SetTag("kern.lock.driver", _store.DriverName);

        while (true)
        {
            LockAcquireResult result = await _store.TryAcquireAsync(name, ownerToken, ttl, cancellationToken);
            if (result.Acquired)
            {
                activity?.SetTag("kern.lock.outcome", "acquired");
                RecordOperation("acquire", "acquired", telemetryHash);
                return new KernLockLease(
                    _store,
                    _logger,
                    name,
                    telemetryHash,
                    ownerToken,
                    result.FencingToken,
                    result.ExpiresAt);
            }

            if (wait == TimeSpan.Zero)
            {
                break;
            }

            TimeSpan elapsed = _timeProvider.GetElapsedTime(startTimestamp);
            TimeSpan remaining = wait - elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                break;
            }

            int jitteredMs = ComputeJitteredDelayMs(delayMs);
            TimeSpan delay = TimeSpan.FromMilliseconds(jitteredMs);
            if (delay > remaining)
            {
                delay = remaining;
            }

            await Task.Delay(delay, _timeProvider, cancellationToken);
            delayMs = Math.Min(delayMs * 2, _maxPollDelayMs);
        }

        activity?.SetTag("kern.lock.outcome", "contended");
        RecordOperation("acquire", "contended", telemetryHash);
        return null;
    }

    public async Task<IKernLockLease> AcquireAsync(
        string name,
        TimeSpan ttl,
        TimeSpan wait = default,
        CancellationToken cancellationToken = default)
    {
        IKernLockLease? lease = await TryAcquireAsync(name, ttl, wait, cancellationToken);
        if (lease is null)
        {
            throw new KernLockContentionException(KernLockValidation.ComputeTelemetryHash(name), wait);
        }

        return lease;
    }

    private static int ComputeJitteredDelayMs(int baseDelayMs)
    {
        int spread = Math.Max(1, baseDelayMs / 5);
        int delta = RandomNumberGenerator.GetInt32(-spread, spread + 1);
        return Math.Max(1, baseDelayMs + delta);
    }

    private static void RecordOperation(string operation, string outcome, string nameHash)
    {
        // Never emit raw lock names in traces or metrics (Rule 14).
        TagList tags = new()
        {
            { "kern.lock.operation", operation },
            { "kern.lock.outcome", outcome },
            { "kern.lock.name_hash", nameHash },
        };
        KernDiagnostics.LockOperations.Add(1, tags);
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Best-effort release failed for distributed lock {NameHash} (fencing token {FencingToken}): {ErrorType}.")]
    private static partial void LogDisposeReleaseFailed(
        ILogger logger,
        string nameHash,
        long fencingToken,
        string errorType);

    private sealed class KernLockLease : IKernLockLease
    {
        private readonly ILockStore _store;
        private readonly ILogger _logger;
        private readonly string _telemetryHash;
        private long _expiresAtUtcTicks;
        private int _released;

        public KernLockLease(
            ILockStore store,
            ILogger logger,
            string name,
            string telemetryHash,
            Guid ownerToken,
            long fencingToken,
            DateTimeOffset expiresAt)
        {
            _store = store;
            _logger = logger;
            Name = name;
            _telemetryHash = telemetryHash;
            OwnerToken = ownerToken;
            FencingToken = fencingToken;
            _expiresAtUtcTicks = expiresAt.ToUniversalTime().Ticks;
        }

        public string Name { get; }

        public long FencingToken { get; }

        public Guid OwnerToken { get; }

        public DateTimeOffset ExpiresAt =>
            new(Interlocked.Read(ref _expiresAtUtcTicks), TimeSpan.Zero);

        public async Task<bool> RenewAsync(TimeSpan ttl, CancellationToken cancellationToken = default)
        {
            KernLockValidation.ValidateTtl(ttl);

            if (Volatile.Read(ref _released) != 0)
            {
                RecordOperation("renew", "rejected", _telemetryHash);
                return false;
            }

            using Activity? activity = KernDiagnostics.LocksSource.StartActivity("kern.lock.renew");
            activity?.SetTag("kern.lock.operation", "renew");
            activity?.SetTag("kern.lock.name_hash", _telemetryHash);
            activity?.SetTag("kern.lock.driver", _store.DriverName);

            LockAcquireResult result = await _store.RenewAsync(Name, OwnerToken, FencingToken, ttl, cancellationToken);
            if (!result.Acquired)
            {
                activity?.SetTag("kern.lock.outcome", "rejected");
                RecordOperation("renew", "rejected", _telemetryHash);
                return false;
            }

            Interlocked.Exchange(ref _expiresAtUtcTicks, result.ExpiresAt.ToUniversalTime().Ticks);
            activity?.SetTag("kern.lock.outcome", "renewed");
            RecordOperation("renew", "renewed", _telemetryHash);
            return true;
        }

        public async Task<bool> ReleaseAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.CompareExchange(ref _released, 1, 0) != 0)
            {
                return false;
            }

            using Activity? activity = KernDiagnostics.LocksSource.StartActivity("kern.lock.release");
            activity?.SetTag("kern.lock.operation", "release");
            activity?.SetTag("kern.lock.name_hash", _telemetryHash);
            activity?.SetTag("kern.lock.driver", _store.DriverName);

            bool released = await _store.ReleaseAsync(Name, OwnerToken, FencingToken, cancellationToken);
            string outcome = released ? "released" : "rejected";
            activity?.SetTag("kern.lock.outcome", outcome);
            RecordOperation("release", outcome, _telemetryHash);
            return released;
        }

        public async ValueTask DisposeAsync()
        {
            if (Volatile.Read(ref _released) != 0)
            {
                return;
            }

            try
            {
                _ = await ReleaseAsync(CancellationToken.None);
            }
#pragma warning disable CA1031 // Best-effort lock release during DisposeAsync must not mask body exceptions.
            catch (Exception ex)
            {
                LogDisposeReleaseFailed(_logger, _telemetryHash, FencingToken, ex.GetType().Name);
            }
#pragma warning restore CA1031
        }
    }
}
