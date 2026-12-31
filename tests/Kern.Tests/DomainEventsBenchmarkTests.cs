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
