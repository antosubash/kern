namespace Kern.Verify;

/// <summary>
/// Stores the latest <see cref="VerifyReport"/> within a host's service container (no global static state).
/// </summary>
public interface IKernVerifyReportStore
{
    VerifyReport? GetLatest();

    void Record(VerifyReport report);
}

/// <summary>
/// Thread-safe in-memory <see cref="IKernVerifyReportStore"/> scoped to a single host instance.
/// </summary>
public sealed class InMemoryVerifyReportStore : IKernVerifyReportStore
{
    private VerifyReport? _latest;

    public VerifyReport? GetLatest() => Volatile.Read(ref _latest);

    public void Record(VerifyReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        Volatile.Write(ref _latest, report);
    }
}
