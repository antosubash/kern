namespace Kern.LoadTest;

public readonly record struct LoadTestLatencySummary(
    double P50Ms,
    double P95Ms,
    double P99Ms,
    double MinMs,
    double MaxMs)
{
    public static LoadTestLatencySummary Empty { get; } = new(0, 0, 0, 0, 0);
}

public sealed class LoadTestLatencyRecorder
{
    private readonly Lock _lock = new();
    private readonly List<double> _samplesMs = [];

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _samplesMs.Count;
            }
        }
    }

    public void Record(TimeSpan elapsed)
    {
        double ms = Math.Max(0, elapsed.TotalMilliseconds);
        lock (_lock)
        {
            _samplesMs.Add(ms);
        }
    }

    public LoadTestLatencySummary Summarize()
    {
        double[] snapshot;
        lock (_lock)
        {
            if (_samplesMs.Count == 0)
            {
                return LoadTestLatencySummary.Empty;
            }

            snapshot = [.. _samplesMs];
        }

        Array.Sort(snapshot);
        return new LoadTestLatencySummary(
            P50Ms: Percentile(snapshot, 0.50),
            P95Ms: Percentile(snapshot, 0.95),
            P99Ms: Percentile(snapshot, 0.99),
            MinMs: snapshot[0],
            MaxMs: snapshot[^1]);
    }

    private static double Percentile(double[] sorted, double percentile)
    {
        if (sorted.Length == 1)
        {
            return sorted[0];
        }

        double rank = percentile * (sorted.Length - 1);
        int lower = (int)Math.Floor(rank);
        int upper = (int)Math.Ceiling(rank);
        if (lower == upper)
        {
            return sorted[lower];
        }

        double weight = rank - lower;
        return sorted[lower] + ((sorted[upper] - sorted[lower]) * weight);
    }
}
