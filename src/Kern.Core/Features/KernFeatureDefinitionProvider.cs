using System.Diagnostics;
using Kern.Core.Diagnostics;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.FeatureManagement;
using Microsoft.FeatureManagement.FeatureFilters;

namespace Kern.Core.Features;

/// <summary>
/// <see cref="IFeatureDefinitionProvider"/> backed by <see cref="IFeatureFlagStore"/> and
/// read-through cached via <see cref="HybridCache"/> for multi-node scalability.
/// Stores JSON-serializable DTOs in <see cref="HybridCache"/> so L2 stores (PostgreSQL/Redis)
/// work cleanly without serializing <see cref="FeatureDefinition"/> object graphs.
/// </summary>
public sealed class KernFeatureDefinitionProvider : IFeatureDefinitionProvider
{
    private static readonly string[] _cacheTags = [KernFeatureFlagsConstants.CacheTag];

    private readonly IFeatureFlagStore _store;
    private readonly HybridCache _cache;
    private readonly KernFeatureFlagsOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly HybridCacheEntryOptions _entryOptions;

    public KernFeatureDefinitionProvider(
        IFeatureFlagStore store,
        HybridCache cache,
        KernFeatureFlagsOptions options,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(options);

        _store = store;
        _cache = cache;
        _options = options;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _entryOptions = new HybridCacheEntryOptions
        {
            Expiration = options.CacheTtl,
            LocalCacheExpiration = options.CacheTtl,
        };
    }

    public async Task<FeatureDefinition?> GetFeatureDefinitionAsync(string featureName)
    {
        if (string.IsNullOrWhiteSpace(featureName) || !_options.DeclaredFlags.TryGetValue(featureName, out DeclaredFeatureFlag? declared))
        {
            RecordDiagnostic(featureName ?? string.Empty, "undeclared");
            return null;
        }

        string cacheKey = GetCacheKey(featureName);
        CachedFeatureEntry entry = await GetOrCreateEntryAsync(cacheKey, featureName, declared);

        // Enforce expiry against injected TimeProvider so deterministic FakeTimeProvider tests
        // observe TTL propagation even when HybridCache's internal L1 clock uses Environment.TickCount64.
        if (entry.ExpiresAt <= _timeProvider.GetUtcNow())
        {
            await _cache.RemoveAsync(cacheKey, CancellationToken.None);
            entry = await GetOrCreateEntryAsync(cacheKey, featureName, declared);
        }

        FeatureDefinition definition = ToFeatureDefinition(entry.Definition);
        RecordDiagnostic(featureName, entry.Definition.Enabled ? "enabled" : "disabled");
        return definition;
    }

    private ValueTask<CachedFeatureEntry> GetOrCreateEntryAsync(
        string cacheKey,
        string featureName,
        DeclaredFeatureFlag declared) =>
        _cache.GetOrCreateAsync(
            cacheKey,
            (Store: _store, Name: featureName, Declared: declared, TimeProvider: _timeProvider, Ttl: _options.CacheTtl),
            static async (state, ct) =>
            {
                await state.Store.EnsureSchemaAsync(ct);
                FeatureFlagDefinition? persisted = await state.Store.GetAsync(state.Name, ct);
                DateTimeOffset now = state.TimeProvider.GetUtcNow();
                FeatureFlagDefinition effective = persisted
                    ?? FeatureFlagDefinition.FromDeclared(state.Declared, now);
                return new CachedFeatureEntry(effective, now.Add(state.Ttl));
            },
            _entryOptions,
            _cacheTags,
            CancellationToken.None);

    public async IAsyncEnumerable<FeatureDefinition> GetAllFeatureDefinitionsAsync()
    {
        foreach (string name in _options.DeclaredFlags.Keys.Order(StringComparer.Ordinal))
        {
            FeatureDefinition? definition = await GetFeatureDefinitionAsync(name);
            if (definition is not null)
            {
                yield return definition;
            }
        }
    }

    public async Task<FeatureFlagDefinition> GetEffectiveDefinitionAsync(
        string featureName,
        CancellationToken cancellationToken = default)
    {
        KernFeatureFlagValidation.ValidateName(featureName);
        if (!_options.DeclaredFlags.TryGetValue(featureName, out DeclaredFeatureFlag? declared))
        {
            throw new ArgumentException($"Feature flag '{featureName}' is not declared.", nameof(featureName));
        }

        await _store.EnsureSchemaAsync(cancellationToken);
        FeatureFlagDefinition? persisted = await _store.GetAsync(featureName, cancellationToken);
        return persisted ?? FeatureFlagDefinition.FromDeclared(declared, _timeProvider.GetUtcNow());
    }

    public ValueTask InvalidateAsync(string featureName, CancellationToken cancellationToken = default)
    {
        KernFeatureFlagValidation.ValidateName(featureName);
        return _cache.RemoveAsync(GetCacheKey(featureName), cancellationToken);
    }

    public ValueTask InvalidateAllAsync(CancellationToken cancellationToken = default) =>
        _cache.RemoveByTagAsync(KernFeatureFlagsConstants.CacheTag, cancellationToken);

    public static FeatureDefinition ToFeatureDefinition(FeatureFlagDefinition flag)
    {
        ArgumentNullException.ThrowIfNull(flag);

        if (!flag.Enabled)
        {
            return new FeatureDefinition
            {
                Name = flag.Name,
                Status = FeatureStatus.Disabled,
                EnabledFor = [],
            };
        }

        bool hasTargeting = flag.AllowedUsers.Count > 0 || flag.AllowedRoles.Count > 0;
        if (hasTargeting)
        {
            TargetingFilterSettings settings = new()
            {
                Audience = new Audience
                {
                    Users = [.. flag.AllowedUsers],
                    Groups =
                    [
                        .. flag.AllowedRoles.Select(static role => new GroupRollout
                        {
                            Name = role,
                            RolloutPercentage = 100,
                        }),
                    ],
                    DefaultRolloutPercentage = flag.Percentage,
                },
            };

            return new FeatureDefinition
            {
                Name = flag.Name,
                Status = FeatureStatus.Conditional,
                EnabledFor =
                [
                    new FeatureFilterConfiguration
                    {
                        Name = KernFeatureFlagsConstants.TargetingFilterName,
                        ParametersObject = settings,
                    },
                ],
            };
        }

        if (flag.Percentage <= 0)
        {
            return new FeatureDefinition
            {
                Name = flag.Name,
                Status = FeatureStatus.Disabled,
                EnabledFor = [],
            };
        }

        if (flag.Percentage >= 100)
        {
            return new FeatureDefinition
            {
                Name = flag.Name,
                Status = FeatureStatus.Conditional,
                EnabledFor =
                [
                    new FeatureFilterConfiguration
                    {
                        Name = KernFeatureFlagsConstants.AlwaysOnFilterName,
                    },
                ],
            };
        }

        return new FeatureDefinition
        {
            Name = flag.Name,
            Status = FeatureStatus.Conditional,
            EnabledFor =
            [
                new FeatureFilterConfiguration
                {
                    Name = KernFeatureFlagsConstants.PercentageFilterName,
                    ParametersObject = new PercentageFilterSettings
                    {
                        Value = flag.Percentage,
                    },
                },
            ],
        };
    }

    private static string GetCacheKey(string featureName) =>
        KernFeatureFlagsConstants.CacheKeyPrefix + featureName;

    private static void RecordDiagnostic(string featureName, string outcome)
    {
        // Rule 14: tag only declared flag names and bounded outcomes — never user IDs, emails, or roles.
        string safeName = outcome == "undeclared" ? "undeclared" : featureName;
        using Activity? activity = KernDiagnostics.FeaturesSource.StartActivity("feature.evaluate");
        activity?.SetTag("kern.feature.name", safeName);
        activity?.SetTag("kern.feature.outcome", outcome);

        TagList tags = new()
        {
            { "kern.feature.name", safeName },
            { "kern.feature.outcome", outcome },
        };
        KernDiagnostics.FeatureEvaluations.Add(1, tags);
    }

    private sealed record CachedFeatureEntry(FeatureFlagDefinition Definition, DateTimeOffset ExpiresAt);
}
