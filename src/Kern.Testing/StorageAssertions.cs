using System.Text;
using Kern.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Testing;

/// <summary>
/// Scoped assertions over objects stored in a <see cref="KernTestApp{TEntryPoint}"/> instance.
/// </summary>
public sealed class KernStorageAssertions
{
    private readonly Func<IServiceProvider> _servicesAccessor;

    internal KernStorageAssertions(Func<IServiceProvider> servicesAccessor)
    {
        _servicesAccessor = servicesAccessor;
    }

    public async Task AssertExistsAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        IKernStorage storage = ResolveStorage();
        bool exists = await storage.ExistsAsync(key, cancellationToken);
        if (!exists)
        {
            throw new KernAssertionException($"Expected storage object '{key}' to exist, but it was not found.");
        }
    }

    public async Task AssertMissingAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        IKernStorage storage = ResolveStorage();
        bool exists = await storage.ExistsAsync(key, cancellationToken);
        if (exists)
        {
            throw new KernAssertionException($"Expected storage object '{key}' to be missing, but it exists.");
        }
    }

    public async Task<string> ReadStringAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        IKernStorage storage = ResolveStorage();
        await using StorageObject? stored = await storage.GetAsync(key, cancellationToken);
        if (stored is null)
        {
            throw new KernAssertionException($"Expected storage object '{key}' to exist before reading, but it was not found.");
        }

        using StreamReader reader = new(stored.Content, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        return await reader.ReadToEndAsync(cancellationToken);
    }

    private IKernStorage ResolveStorage() =>
        _servicesAccessor().GetService<IKernStorage>()
        ?? throw new InvalidOperationException("Kern.Storage is not registered in this application.");
}
