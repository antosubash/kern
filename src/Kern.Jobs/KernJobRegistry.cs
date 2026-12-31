using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Jobs;

public sealed class KernJobRegistry
{
    internal static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private readonly FrozenDictionary<Type, KernJobRegistration> _byType;
    private readonly FrozenDictionary<string, KernJobRegistration> _byName;
    private readonly FrozenDictionary<string, IJobInvoker> _invokersByName;

    public KernJobRegistry(KernJobsOptions options)
        : this(options, internalJobs: null)
    {
    }

    internal KernJobRegistry(KernJobsOptions options, IEnumerable<KernJobRegistration>? internalJobs)
    {
        ArgumentNullException.ThrowIfNull(options);

        Dictionary<Type, KernJobRegistration> byType = [];
        Dictionary<string, KernJobRegistration> byName = new(StringComparer.Ordinal);
        Dictionary<string, IJobInvoker> invokersByName = new(StringComparer.Ordinal);

        IEnumerable<KernJobRegistration> allRegistrations = internalJobs is null
            ? options.Jobs
            : options.Jobs.Concat(internalJobs);

        foreach (KernJobRegistration registration in allRegistrations)
        {
            if (!typeof(IKernJob).IsAssignableFrom(registration.JobType))
            {
                throw new InvalidOperationException(
                    $"Job type '{registration.JobType.Name}' must implement {nameof(IKernJob)}.");
            }

            byType.Add(registration.JobType, registration);
            byName.Add(registration.Name, registration);
            invokersByName.Add(registration.Name, CreateInvoker(registration.JobType));
        }

        _byType = byType.ToFrozenDictionary();
        _byName = byName.ToFrozenDictionary(StringComparer.Ordinal);
        _invokersByName = invokersByName.ToFrozenDictionary(StringComparer.Ordinal);
    }

    public KernJobRegistration GetRequired(Type jobType)
    {
        ArgumentNullException.ThrowIfNull(jobType);

        if (_byType.TryGetValue(jobType, out KernJobRegistration? registration))
        {
            return registration;
        }

        throw new InvalidOperationException(
            $"Job type '{jobType.Name}' is not registered in KernJobsOptions.");
    }

    public bool TryGet(string name, out KernJobRegistration? registration)
    {
        ArgumentNullException.ThrowIfNull(name);
        return _byName.TryGetValue(name, out registration);
    }

    internal IJobInvoker GetInvoker(KernJobRegistration registration) => _invokersByName[registration.Name];

    private static IJobInvoker CreateInvoker(Type jobType)
    {
        Type invokerType = typeof(JobInvoker<>).MakeGenericType(jobType);
        return (IJobInvoker)Activator.CreateInstance(invokerType)!;
    }

    internal interface IJobInvoker
    {
        object Deserialize(string payloadJson);

        Task InvokeAsync(IServiceProvider services, object job, CancellationToken cancellationToken);

        Task InvokeAsync(IServiceProvider services, string payloadJson, CancellationToken cancellationToken);
    }

    private sealed class JobInvoker<TJob> : IJobInvoker
        where TJob : IKernJob
    {
        public object Deserialize(string payloadJson)
        {
            TJob? job = JsonSerializer.Deserialize<TJob>(payloadJson, SerializerOptions);
            return job is null
                ? throw new JsonException("Job payload deserialized to null.")
                : job;
        }

        public async Task InvokeAsync(IServiceProvider services, object job, CancellationToken cancellationToken)
        {
            IKernJobHandler<TJob> handler = services.GetRequiredService<IKernJobHandler<TJob>>();
            await handler.HandleAsync((TJob)job, cancellationToken);
        }

        public Task InvokeAsync(IServiceProvider services, string payloadJson, CancellationToken cancellationToken)
        {
            object job = Deserialize(payloadJson);
            return InvokeAsync(services, job, cancellationToken);
        }
    }
}
