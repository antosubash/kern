using System.Diagnostics.CodeAnalysis;

namespace Kern.Data.Seeding;

/// <summary>
/// Explicit, idempotent database seeder executed via <c>db:seed</c> or <c>KernTestApp.SeedAsync</c>.
/// Registered explicitly via <c>AddSeeder&lt;TSeeder&gt;()</c> with zero reflection scanning (Rule 10).
/// </summary>
public interface IKernSeeder
{
    /// <summary>
    /// Unique lowercase identifier (e.g., <c>playground.tasks</c>).
    /// </summary>
    string Name { get; }

    /// <summary>
    /// Deterministic execution order (ascending; ties broken by <see cref="Name"/>).
    /// </summary>
    int Order => 0;

    /// <summary>
    /// Defaults to <c>false</c>. Seeders with <c>false</c> are always refused in Production environments.
    /// Seeders with <c>true</c> still require explicit <c>--allow-production</c> confirmation (Rule 11).
    /// </summary>
    bool AllowInProduction => false;

    Task SeedAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Explicit registry of seeder types registered at startup.
/// </summary>
public sealed class KernSeederOptions
{
    public IList<Type> SeederTypes { get; } = [];

    public KernSeederOptions AddSeeder<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TSeeder>()
        where TSeeder : class, IKernSeeder
    {
        if (!SeederTypes.Contains(typeof(TSeeder)))
        {
            SeederTypes.Add(typeof(TSeeder));
        }

        return this;
    }
}

public sealed record KernSeederExecution(
    string Name,
    int Order,
    bool AllowInProduction,
    bool Executed,
    TimeSpan Duration);

public sealed record KernSeederResult(
    IReadOnlyList<KernSeederExecution> Executions,
    bool DryRun);

public interface IKernSeederRunner
{
    Task<KernSeederResult> RunAsync(
        string? seederName = null,
        bool allowProduction = false,
        bool dryRun = false,
        CancellationToken cancellationToken = default);
}
