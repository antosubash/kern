using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Kern.Data.Seeding;

/// <summary>
/// Validates seeder names and executes registered <see cref="IKernSeeder"/> implementations
/// in deterministic <c>(Order, Name)</c> sequence inside isolated DI scopes with fail-closed
/// Production environment gating (Rules 9, 10 &amp; 11).
/// </summary>
public sealed class KernSeederRunner : IKernSeederRunner
{
    public const int MaxSeederNameLength = 128;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IHostEnvironment _environment;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _descriptorLock = new();
    private IReadOnlyList<SeederDescriptor>? _cachedDescriptors;

    public KernSeederRunner(
        IServiceScopeFactory scopeFactory,
        IHostEnvironment environment,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);
        ArgumentNullException.ThrowIfNull(environment);

        _scopeFactory = scopeFactory;
        _environment = environment;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<KernSeederResult> RunAsync(
        string? seederName = null,
        bool allowProduction = false,
        bool dryRun = false,
        CancellationToken cancellationToken = default)
    {
        if (seederName is not null && !IsValidSeederName(seederName))
        {
            throw new ArgumentException(
                $"Invalid seeder name '{seederName}'. Use lowercase ASCII letters, digits, '.', '_', or '-'.",
                nameof(seederName));
        }

        IReadOnlyList<SeederDescriptor> descriptors = GetOrDiscoverDescriptors();

        IReadOnlyList<SeederDescriptor> selected;
        if (seederName is not null)
        {
            SeederDescriptor? match = descriptors.FirstOrDefault(
                d => string.Equals(d.Name, seederName, StringComparison.Ordinal));
            if (match is null)
            {
                throw new ArgumentException($"Unknown seeder '{seederName}'.", nameof(seederName));
            }

            selected = [match];
        }
        else
        {
            selected = descriptors;
        }

        if (_environment.IsProduction() && !dryRun)
        {
            List<string> disallowed = [.. selected.Where(static d => !d.AllowInProduction).Select(static d => d.Name)];
            if (disallowed.Count > 0)
            {
                throw new InvalidOperationException(
                    $"Refusing to run non-production seeder(s) in Production: {string.Join(", ", disallowed)}.");
            }

            if (!allowProduction)
            {
                throw new InvalidOperationException(
                    "Refusing to run seeders in Production without explicit '--allow-production' confirmation.");
            }
        }

        List<KernSeederExecution> executions = new(selected.Count);
        foreach (SeederDescriptor descriptor in selected)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (dryRun)
            {
                executions.Add(new KernSeederExecution(
                    descriptor.Name,
                    descriptor.Order,
                    descriptor.AllowInProduction,
                    Executed: false,
                    Duration: TimeSpan.Zero));
                continue;
            }

            long start = _timeProvider.GetTimestamp();
            await using AsyncServiceScope scope = _scopeFactory.CreateAsyncScope();
            IKernSeeder instance = scope.ServiceProvider.GetService(descriptor.ImplementationType) as IKernSeeder
                ?? scope.ServiceProvider
                    .GetServices<IKernSeeder>()
                    .First(s => s.GetType() == descriptor.ImplementationType);

            await instance.SeedAsync(cancellationToken);
            TimeSpan elapsed = _timeProvider.GetElapsedTime(start);

            executions.Add(new KernSeederExecution(
                descriptor.Name,
                descriptor.Order,
                descriptor.AllowInProduction,
                Executed: true,
                Duration: elapsed));
        }

        return new KernSeederResult(executions, dryRun);
    }

    private IReadOnlyList<SeederDescriptor> GetOrDiscoverDescriptors()
    {
        IReadOnlyList<SeederDescriptor>? cached = Volatile.Read(ref _cachedDescriptors);
        if (cached is not null)
        {
            return cached;
        }

        lock (_descriptorLock)
        {
            if (_cachedDescriptors is not null)
            {
                return _cachedDescriptors;
            }

            IReadOnlyList<SeederDescriptor> discovered = DiscoverAndValidateDescriptors();
            Volatile.Write(ref _cachedDescriptors, discovered);
            return discovered;
        }
    }

    public static bool IsValidSeederName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > MaxSeederNameLength)
        {
            return false;
        }

        if (name[0] is < 'a' or > 'z')
        {
            return false;
        }

        for (int i = 1; i < name.Length; i++)
        {
            char c = name[i];
            bool ok = (c is >= 'a' and <= 'z') || (c is >= '0' and <= '9') || c is '.' or '_' or '-';
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }

    private List<SeederDescriptor> DiscoverAndValidateDescriptors()
    {
        using IServiceScope scope = _scopeFactory.CreateScope();
        List<IKernSeeder> instances = [.. scope.ServiceProvider.GetServices<IKernSeeder>()];

        List<string> errors = [];
        HashSet<string> seenNames = new(StringComparer.Ordinal);
        List<SeederDescriptor> descriptors = new(instances.Count);

        foreach (IKernSeeder seeder in instances)
        {
            if (!IsValidSeederName(seeder.Name))
            {
                errors.Add(
                    $"Seeder '{seeder.GetType().Name}' has invalid name '{seeder.Name}'. Use lowercase ASCII letters, digits, '.', '_', or '-'.");
                continue;
            }

            if (!seenNames.Add(seeder.Name))
            {
                errors.Add($"Duplicate seeder name '{seeder.Name}'.");
                continue;
            }

            descriptors.Add(new SeederDescriptor(
                seeder.GetType(),
                seeder.Name,
                seeder.Order,
                seeder.AllowInProduction));
        }

        if (errors.Count > 0)
        {
            throw new Kern.Core.KernStartupException(errors);
        }

        descriptors.Sort(static (a, b) =>
        {
            int cmp = a.Order.CompareTo(b.Order);
            return cmp != 0 ? cmp : string.CompareOrdinal(a.Name, b.Name);
        });

        return descriptors;
    }

    private sealed record SeederDescriptor(
        Type ImplementationType,
        string Name,
        int Order,
        bool AllowInProduction);
}
