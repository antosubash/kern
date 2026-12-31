using System.Diagnostics;
using System.Security.Cryptography;
using Kern.Core.Locks;

namespace Kern.Jobs.Worker;

internal static class KernJobOverlapLock
{
    public static int GetEffectiveMaxConcurrent(KernJobOptions options)
    {
        if (options.MaxConcurrent is { } maxConcurrent)
        {
            return maxConcurrent;
        }

        return options.WithoutOverlapping ? 1 : 0;
    }

    public static async Task<OverlapLockResult> TryAcquireAsync(
        IKernLock? distributedLock,
        KernJobRegistration registration,
        object? deserializedJob,
        Activity? activity,
        CancellationToken cancellationToken)
    {
        int maxConcurrent = GetEffectiveMaxConcurrent(registration.Options);
        if (maxConcurrent <= 0)
        {
            return OverlapLockResult.NotRequired;
        }

        if (distributedLock is null)
        {
            throw new InvalidOperationException(
                $"Job '{registration.Name}' enables overlap/concurrency control, but IKernLock is not registered. " +
                "Install KernLocksPackage or register an IKernLock implementation.");
        }

        string baseKey = BuildLockKey(registration, deserializedJob);
        activity?.SetTag("kern.job.overlap_lock_hash", KernLockValidation.ComputeTelemetryHash(baseKey));

        TimeSpan ttl = registration.Options.OverlapLockTtl;

        if (maxConcurrent == 1)
        {
            IKernLockLease? lease = await distributedLock.TryAcquireAsync(baseKey, ttl, TimeSpan.Zero, cancellationToken);
            return lease is not null ? OverlapLockResult.Acquired(lease) : OverlapLockResult.Contended;
        }

        // Start at a random slot to spread contention evenly across concurrent worker nodes.
        int startOffset = RandomNumberGenerator.GetInt32(0, maxConcurrent);
        for (int i = 0; i < maxConcurrent; i++)
        {
            int slot = (startOffset + i) % maxConcurrent;
            string slotKey = $"{baseKey}:s:{slot}";
            IKernLockLease? lease = await distributedLock.TryAcquireAsync(slotKey, ttl, TimeSpan.Zero, cancellationToken);
            if (lease is not null)
            {
                return OverlapLockResult.Acquired(lease);
            }
        }

        return OverlapLockResult.Contended;
    }

    internal static string BuildLockKey(KernJobRegistration registration, object? deserializedJob)
    {
        if (registration.Options.OverlapKeySelector is null)
        {
            return $"kern:job-overlap:{KernLockValidation.ComputeNameHash(registration.Name)}";
        }

        if (deserializedJob is null)
        {
            throw new InvalidOperationException(
                $"Job '{registration.Name}' configures OverlapBy, but the job payload could not be deserialized.");
        }

        string rawKey = registration.Options.OverlapKeySelector(deserializedJob);
        KernJobsValidator.ValidateKey(rawKey, "OverlapKey", KernJobsValidator.MaxDeduplicationKeyLength);

        string compositeHash = KernLockValidation.ComputeNameHash($"{registration.Name}\0{rawKey}");
        return $"kern:job-overlap:{compositeHash}";
    }

    internal readonly record struct OverlapLockResult(bool Required, bool IsAcquired, IKernLockLease? Lease)
    {
        public static OverlapLockResult NotRequired => new(false, true, null);

        public static OverlapLockResult Contended => new(true, false, null);

        public static OverlapLockResult Acquired(IKernLockLease lease) => new(true, true, lease);
    }
}
