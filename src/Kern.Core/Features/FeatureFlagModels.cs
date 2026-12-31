namespace Kern.Core.Features;

/// <summary>
/// Persisted state and targeting rules for a declared multi-node feature flag.
/// </summary>
public sealed record FeatureFlagDefinition(
    string Name,
    bool Enabled,
    int Percentage,
    IReadOnlyList<string> AllowedUsers,
    IReadOnlyList<string> AllowedRoles,
    string? Description,
    DateTimeOffset UpdatedAt)
{
    public static FeatureFlagDefinition FromDeclared(DeclaredFeatureFlag declared, DateTimeOffset updatedAt)
    {
        ArgumentNullException.ThrowIfNull(declared);
        return new FeatureFlagDefinition(
            declared.Name,
            declared.DefaultEnabled,
            declared.DefaultPercentage,
            [],
            [],
            declared.Description,
            updatedAt);
    }

    public FeatureFlagDefinition Normalize()
    {
        string[] users = AllowedUsers is { Count: > 0 }
            ? [.. AllowedUsers.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)]
            : [];
        string[] roles = AllowedRoles is { Count: > 0 }
            ? [.. AllowedRoles.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)]
            : [];

        return this with
        {
            AllowedUsers = users,
            AllowedRoles = roles,
        };
    }
}

/// <summary>
/// Compile-time/startup declaration of a valid feature flag registered in <see cref="KernFeatureFlagsOptions"/>.
/// </summary>
public sealed record DeclaredFeatureFlag(
    string Name,
    string? Description,
    bool DefaultEnabled,
    int DefaultPercentage);

public static class KernFeatureFlagsConstants
{
    public const int MaxNameLength = 128;
    public const int MaxDescriptionLength = 512;
    public const int MaxTargetEntryLength = 128;
    public const int MaxTargetEntries = 500;
    public const string CacheTag = "kern:features";
    public const string CacheKeyPrefix = "kern:features:";
    public const string AlwaysOnFilterName = "AlwaysOn";
    public const string TargetingFilterName = "Targeting";
    public const string PercentageFilterName = "Percentage";
    public static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan MaxCacheTtl = TimeSpan.FromDays(1);
}
