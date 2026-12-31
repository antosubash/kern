using Microsoft.Extensions.DependencyInjection;

namespace Kern.Jobs.Middleware;

public sealed record KernJobMiddlewareContext(
    string JobName,
    string Queue,
    int Attempt,
    int MaxAttempts,
    object Job);

public interface IKernJobMiddleware
{
    Task InvokeAsync(
        KernJobMiddlewareContext context,
        Func<CancellationToken, Task> next,
        CancellationToken cancellationToken);
}

internal static class KernJobMiddlewarePipeline
{
    public static Task InvokeAsync(
        IList<Type> middlewareTypes,
        IServiceProvider serviceProvider,
        ReservedJob job,
        object deserializedJob,
        Func<CancellationToken, Task> terminal,
        CancellationToken cancellationToken)
    {
        if (middlewareTypes.Count == 0)
        {
            return terminal(cancellationToken);
        }

        KernJobMiddlewareContext context = new(
            job.JobType,
            job.Queue,
            job.Attempts,
            job.MaxAttempts,
            deserializedJob);

        Func<CancellationToken, Task> next = terminal;
        for (int i = middlewareTypes.Count - 1; i >= 0; i--)
        {
            Type middlewareType = middlewareTypes[i];
            Func<CancellationToken, Task> currentNext = next;
            next = token =>
            {
                IKernJobMiddleware middleware = (IKernJobMiddleware)ActivatorUtilities.GetServiceOrCreateInstance(
                    serviceProvider,
                    middlewareType);
                return middleware.InvokeAsync(context, currentNext, token);
            };
        }

        return next(cancellationToken);
    }
}
