namespace Kern.Core.Features;

/// <summary>
/// Configuration and declared-flag registry for multi-node feature flags.
/// </summary>
public sealed class KernFeatureFlagsOptions
{
    private readonly Dictionary<string, DeclaredFeatureFlag> _declaredFlags = new(StringComparer.Ordinal);
    private readonly List<string> _declarationErrors = [];

    /// <summary>
    /// Optional PostgreSQL connection string for <c>PostgresFeatureFlagStore</c>.
    /// When omitted, <see cref="InMemoryFeatureFlagStore"/> is used for local dev and tests.
    /// </summary>
    public string? PostgresConnectionString { get; set; }

    /// <summary>
    /// Duration feature flag definitions remain cached across evaluations in <c>HybridCache</c>.
    /// </summary>
    public TimeSpan CacheTtl { get; set; } = KernFeatureFlagsConstants.DefaultCacheTtl;

    public IReadOnlyDictionary<string, DeclaredFeatureFlag> DeclaredFlags => _declaredFlags;

    internal IReadOnlyList<string> DeclarationErrors => _declarationErrors;

    /// <summary>
    /// Declares a valid feature flag so startup validation, CLI commands, and Inertia helpers
    /// reject unknown or misspelled flag names loudly (Rule 11).
    /// </summary>
    public KernFeatureFlagsOptions DeclareFlag(
        string name,
        string? description = null,
        bool defaultEnabled = false,
        int defaultPercentage = 100)
    {
        if (!KernFeatureFlagValidation.TryValidateName(name, out string? nameError))
        {
            _declarationErrors.Add($"Declared feature flag name is invalid: {nameError}");
            return this;
        }

        if (_declaredFlags.ContainsKey(name))
        {
            _declarationErrors.Add($"Feature flag '{name}' is declared more than once.");
            return this;
        }

        if (!KernFeatureFlagValidation.TryValidateDescription(description, out string? descriptionError))
        {
            _declarationErrors.Add($"Feature flag '{name}' description is invalid: {descriptionError}");
        }

        if (!KernFeatureFlagValidation.TryValidatePercentage(defaultPercentage, out string? percentageError))
        {
            _declarationErrors.Add($"Feature flag '{name}' defaultPercentage is invalid: {percentageError}");
        }

        _declaredFlags[name] = new DeclaredFeatureFlag(
            name,
            description,
            defaultEnabled,
            defaultPercentage);

        return this;
    }

    public bool IsDeclared(string name) =>
        !string.IsNullOrEmpty(name) && _declaredFlags.ContainsKey(name);
}
