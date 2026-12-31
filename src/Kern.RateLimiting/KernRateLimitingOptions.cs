using Microsoft.AspNetCore.Http;

namespace Kern.RateLimiting;

public sealed class KernRateLimitingOptions
{
    private readonly List<KernRateLimitPolicyDefinition> _policyEntries = [];
    private readonly List<string> _excludedPaths = ["/up", "/ready"];

    public string? PostgresConnectionString { get; set; }

    public string? GlobalPolicy { get; set; }

    internal IReadOnlyList<KernRateLimitPolicyDefinition> PolicyEntries => _policyEntries;

    public IReadOnlyDictionary<string, KernRateLimitPolicyDefinition> Policies
    {
        get
        {
            Dictionary<string, KernRateLimitPolicyDefinition> policies = new(StringComparer.OrdinalIgnoreCase);
            foreach (KernRateLimitPolicyDefinition entry in _policyEntries)
            {
                if (!string.IsNullOrWhiteSpace(entry.Name) && !policies.ContainsKey(entry.Name))
                {
                    policies.Add(entry.Name, entry);
                }
            }

            return policies;
        }
    }

    public IReadOnlyList<string> ExcludedPaths => _excludedPaths;

    public KernRateLimitingOptions AddFixedWindow(
        string name,
        int permitLimit,
        TimeSpan window,
        Func<HttpContext, string>? partitionResolver = null)
    {
        _policyEntries.Add(new KernRateLimitPolicyDefinition(
            name,
            permitLimit,
            window,
            partitionResolver ?? KernRateLimitPartition.ByUserOrIp));

        return this;
    }

    public KernRateLimitingOptions ExcludeGlobalPath(string path)
    {
        // Keep invalid/blank entries so KernRateLimitingValidator reports them explicitly instead of dropping them.
        if (string.IsNullOrWhiteSpace(path) ||
            !_excludedPaths.Contains(path, StringComparer.OrdinalIgnoreCase))
        {
            _excludedPaths.Add(path);
        }

        return this;
    }

    public KernRateLimitingOptions ClearExcludedPaths()
    {
        _excludedPaths.Clear();
        return this;
    }
}
