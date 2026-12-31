using Kern.Core.Notifications;
using Kern.Data.Notifications;
using Kern.Data.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Kern.Tests;

public sealed class NotificationBenchmarkTests
{
    [Fact]
    public async Task NotificationStoreAndDispatch_InMemoryVsPostgres()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (int warmup, int iterations) = HotPathBenchmarkMetrics.GetCounts();

        InMemoryNotificationStore inMemory = new(TimeProvider.System);
        await RunStoreBenchAsync("InMemory", inMemory, warmup, iterations, ct);

        string? pgAdminUrl = HotPathBenchmarkMetrics.GetPostgresConnectionString();
        if (pgAdminUrl is not null)
        {
            await using KernPostgresTestDatabase database = await HotPathBenchmarkMetrics.CreatePostgresDatabaseAsync(pgAdminUrl, ct);
            await using PostgresNotificationStore postgres = new(database.ConnectionString, TimeProvider.System, useClientClock: false);
            await RunStoreBenchAsync("PostgreSQL", postgres, warmup, iterations, ct);
        }
        else
        {
            HotPathBenchmarkMetrics.WriteSkip("Notification Store Cycle [PostgreSQL]", HotPathBenchmarkMetrics.PostgresUrlEnvVar);
        }
    }

    private static async Task RunStoreBenchAsync(
        string driverLabel,
        INotificationStore store,
        int warmup,
        int iterations,
        CancellationToken ct)
    {
        await store.EnsureSchemaAsync(ct);
        DatabaseNotificationChannel dbChannel = new(store);
        KernNotificationOptions options = new();
        using Microsoft.Extensions.DependencyInjection.ServiceProvider sp = new Microsoft.Extensions.DependencyInjection.ServiceCollection().BuildServiceProvider();
        KernNotifier notifier = new(store, [dbChannel], options, sp, NullLogger<KernNotifier>.Instance, TimeProvider.System);

        HotPathBenchmarkMetrics.BenchmarkResult result = await HotPathBenchmarkMetrics.MeasureAsync(
            $"Notification Dispatch/Read [{driverLabel}]",
            warmup,
            iterations,
            async index =>
            {
                string recipientId = $"bench-user-{index % 10}";
                NotificationDispatchResult dispatch = await notifier.SendNowAsync(
                    new NotificationRecipient(recipientId),
                    new BenchNotification("task.assigned", "Benchmark", "Benchmark payload"),
                    ct);
                Assert.Single(dispatch.Channels);
                _ = await store.GetUnreadCountAsync(recipientId, ct);
                Assert.True(await store.MarkAsReadAsync(dispatch.NotificationId, recipientId, ct));
            });

        HotPathBenchmarkMetrics.WriteResult(result);
    }

    private sealed record BenchNotification(string Type, string Title, string Body) : INotification;
}
