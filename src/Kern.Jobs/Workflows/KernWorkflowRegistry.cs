using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Jobs.Workflows;

public sealed class KernWorkflowRegistry
{
    internal static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private readonly FrozenDictionary<Type, KernWorkflowRegistration> _byType;
    private readonly FrozenDictionary<string, KernWorkflowRegistration> _byName;
    private readonly FrozenDictionary<string, IWorkflowInvoker> _invokersByName;

    public KernWorkflowRegistry(KernJobsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        Dictionary<Type, KernWorkflowRegistration> byType = [];
        Dictionary<string, KernWorkflowRegistration> byName = new(StringComparer.Ordinal);
        Dictionary<string, IWorkflowInvoker> invokersByName = new(StringComparer.Ordinal);

        foreach (KernWorkflowRegistration registration in options.Workflows)
        {
            if (!typeof(IKernWorkflow).IsAssignableFrom(registration.WorkflowType))
            {
                throw new InvalidOperationException(
                    $"Workflow type '{registration.WorkflowType.Name}' must implement {nameof(IKernWorkflow)}.");
            }

            byType.Add(registration.WorkflowType, registration);
            byName.Add(registration.Name, registration);
            invokersByName.Add(registration.Name, CreateInvoker(registration.WorkflowType));
        }

        _byType = byType.ToFrozenDictionary();
        _byName = byName.ToFrozenDictionary(StringComparer.Ordinal);
        _invokersByName = invokersByName.ToFrozenDictionary(StringComparer.Ordinal);
    }

    public KernWorkflowRegistration GetRequired(Type workflowType)
    {
        ArgumentNullException.ThrowIfNull(workflowType);

        if (_byType.TryGetValue(workflowType, out KernWorkflowRegistration? registration))
        {
            return registration;
        }

        throw new InvalidOperationException(
            $"Workflow type '{workflowType.Name}' is not registered in KernJobsOptions.");
    }

    public bool TryGet(string name, out KernWorkflowRegistration? registration)
    {
        ArgumentNullException.ThrowIfNull(name);
        return _byName.TryGetValue(name, out registration);
    }

    internal IWorkflowInvoker GetInvoker(KernWorkflowRegistration registration) =>
        _invokersByName[registration.Name];

    private static IWorkflowInvoker CreateInvoker(Type workflowType)
    {
        Type invokerType = typeof(WorkflowInvoker<>).MakeGenericType(workflowType);
        return (IWorkflowInvoker)Activator.CreateInstance(invokerType)!;
    }

    internal interface IWorkflowInvoker
    {
        Task InvokeAsync(
            IServiceProvider services,
            WorkflowRun run,
            string inputJson,
            CancellationToken cancellationToken);
    }

    private sealed class WorkflowInvoker<TWorkflow> : IWorkflowInvoker
        where TWorkflow : IKernWorkflow
    {
        public async Task InvokeAsync(
            IServiceProvider services,
            WorkflowRun run,
            string inputJson,
            CancellationToken cancellationToken)
        {
            TWorkflow? workflow = JsonSerializer.Deserialize<TWorkflow>(inputJson, SerializerOptions);
            if (workflow is null)
            {
                throw new JsonException("Workflow input deserialized to null.");
            }

            IKernWorkflowHandler<TWorkflow> handler = services.GetRequiredService<IKernWorkflowHandler<TWorkflow>>();
            await handler.ExecuteAsync(run, workflow, cancellationToken);
        }
    }
}
