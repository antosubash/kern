using Kern.Core;
using Kern.Core.Events;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Tests;

public sealed class DomainEventsBenchmarkTests
{
    [Fact]
    public async Task EventDispatch_SyncAndPolymorphicHotPath()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (int warmup, int iterations) = HotPathBenchmarkMetrics.GetCounts();

        KernOptions options = new() { EnableStaticAssets = false };
        options.Packages.Add(new KernEventsPackage(static events =>
        {
            events.Listen<IBenchEvent, NoopInterfaceListener>();
            events.Listen<BenchOrderEvent, NoopConcreteListener>();
        }));

        await using var app = KernApp.Build([], options);
        await using AsyncServiceScope scope = app.Services.CreateAsyncScope();
        IKernEventDispatcher dispatcher = scope.ServiceProvider.GetRequiredService<IKernEventDispatcher>();
        BenchOrderEvent sample = new(42);

        HotPathBenchmarkMetrics.BenchmarkResult result = await HotPathBenchmarkMetrics.MeasureAsync(
            "DomainEvents Dispatch [2 listeners: interface + concrete]",
            warmup,
            iterations,
            _ => new ValueTask(dispatcher.DispatchAsync(sample, ct)));

        HotPathBenchmarkMetrics.WriteResult(result);
        Assert.Equal(iterations, result.Iterations);
    }

    [Fact]
    public async Task ConcurrentStress_ParallelDispatchAcrossScopes_ZeroDroppedExecutions()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const int workers = 8;
        const int perWorker = 250;
        int interfaceCount = 0;
        int concreteCount = 0;

        KernOptions options = new() { EnableStaticAssets = false };
        options.Packages.Add(new KernEventsPackage(events =>
        {
            events.Listen<IBenchEvent>((_, _, _) =>
            {
                Interlocked.Increment(ref interfaceCount);
                return Task.CompletedTask;
            });
            events.Listen<BenchOrderEvent>((_, _, _) =>
            {
                Interlocked.Increment(ref concreteCount);
                return Task.CompletedTask;
            });
        }));

        await using var app = KernApp.Build([], options);

        Task[] tasks = new Task[workers];
        for (int w = 0; w < workers; w++)
        {
            int workerId = w;
            tasks[w] = Task.Run(async () =>
            {
                for (int i = 0; i < perWorker; i++)
                {
                    await using AsyncServiceScope scope = app.Services.CreateAsyncScope();
                    IKernEventDispatcher dispatcher = scope.ServiceProvider.GetRequiredService<IKernEventDispatcher>();
                    await dispatcher.DispatchAsync(new BenchOrderEvent((workerId * perWorker) + i), ct);
                }
            }, ct);
        }

        await Task.WhenAll(tasks);

        Assert.Equal(workers * perWorker, interfaceCount);
        Assert.Equal(workers * perWorker, concreteCount);
    }

    private interface IBenchEvent : IKernEvent;

    private sealed record BenchOrderEvent(int Id) : IBenchEvent;

    private sealed class NoopInterfaceListener : IKernEventListener<IBenchEvent>
    {
        public Task HandleAsync(IBenchEvent @event, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class NoopConcreteListener : IKernEventListener<BenchOrderEvent>
    {
        public Task HandleAsync(BenchOrderEvent @event, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
