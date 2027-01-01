using System.Globalization;
using System.Net;
using Kern.Core.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace Kern.Tests;

public sealed class HttpResilienceBenchmarkTests
{
    private readonly ITestOutputHelper _output;

    public HttpResilienceBenchmarkTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public async Task AddKernStandardResilience_SteadyStateOverhead_RemainsBounded()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (int warmup, int iterations) = HotPathBenchmarkMetrics.GetCounts();

        ServiceCollection services = new();
        services.AddHttpClient("plain-bench")
            .ConfigurePrimaryHttpMessageHandler(() => new FastOkHandler());
        services.AddHttpClient("resilient-bench")
            .ConfigurePrimaryHttpMessageHandler(() => new FastOkHandler())
            .AddKernStandardResilience();

        await using ServiceProvider provider = services.BuildServiceProvider();
        IHttpClientFactory factory = provider.GetRequiredService<IHttpClientFactory>();
        using HttpClient plainClient = factory.CreateClient("plain-bench");
        using HttpClient resilientClient = factory.CreateClient("resilient-bench");
        Uri target = new("https://bench.example.test/ping");

        HotPathBenchmarkMetrics.BenchmarkResult plain = await HotPathBenchmarkMetrics.MeasureAsync(
            "HttpClient GET (plain)",
            warmup,
            iterations,
            async _ =>
            {
                using HttpResponseMessage resp = await plainClient.GetAsync(target, ct);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            });

        HotPathBenchmarkMetrics.BenchmarkResult resilient = await HotPathBenchmarkMetrics.MeasureAsync(
            "HttpClient GET (AddKernStandardResilience)",
            warmup,
            iterations,
            async _ =>
            {
                using HttpResponseMessage resp = await resilientClient.GetAsync(target, ct);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            });

        double meanOverheadUs = (resilient.MeanMs - plain.MeanMs) * 1000.0;
        _output.WriteLine(plain.Format());
        _output.WriteLine(resilient.Format());
        _output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Resilience pipeline steady-state overhead: {meanOverheadUs:F1} us/req"));

        // Steady-state resilience pipeline should add well under 2ms/req even on slow CI runners.
        Assert.True(
            resilient.MeanMs < 2.0,
            $"Expected resilient steady-state mean < 2.0 ms, actual {resilient.MeanMs:F4} ms.");
    }

    [Fact]
    public async Task AddKernStandardResilience_ConcurrentTransientRetries_AllSucceed()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const int concurrency = 32;
        int totalAttempts = 0;

        ServiceCollection services = new();
        services.AddHttpClient("concurrent-retry")
            .ConfigurePrimaryHttpMessageHandler(() => new FailFirstPerHeaderHandler(() => Interlocked.Increment(ref totalAttempts)))
            .AddKernStandardResilience(static options =>
            {
                options.Retry.Delay = TimeSpan.FromMilliseconds(2);
                options.Retry.UseJitter = false;
                options.Retry.MaxRetryAttempts = 2;
                options.CircuitBreaker.MinimumThroughput = 1000;
            });

        await using ServiceProvider provider = services.BuildServiceProvider();
        IHttpClientFactory factory = provider.GetRequiredService<IHttpClientFactory>();
        using HttpClient client = factory.CreateClient("concurrent-retry");

        Task<HttpStatusCode>[] tasks = Enumerable.Range(0, concurrency)
            .Select(async i =>
            {
                using HttpRequestMessage req = new(HttpMethod.Get, new Uri($"https://bench.example.test/item/{i}"));
                req.Headers.Add("X-Request-Id", i.ToString(CultureInfo.InvariantCulture));
                using HttpResponseMessage resp = await client.SendAsync(req, ct);
                return resp.StatusCode;
            })
            .ToArray();

        HttpStatusCode[] statuses = await Task.WhenAll(tasks);

        Assert.All(statuses, static status => Assert.Equal(HttpStatusCode.OK, status));
        Assert.Equal(concurrency * 2, Volatile.Read(ref totalAttempts));
    }

    [Fact]
    public async Task AddKernStandardResilience_AttemptTimeout_CancelsStalledRequest()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        bool observedCancellation = false;

        ServiceCollection services = new();
        services.AddHttpClient("timeout-probe")
            .ConfigurePrimaryHttpMessageHandler(() => new HangingHandler(() => observedCancellation = true))
            .AddKernStandardResilience(static options =>
            {
                KernHttpResilienceExtensions.ApplyBoundedTimeouts(
                    options,
                    attemptTimeout: TimeSpan.FromMilliseconds(150),
                    disableRetriesForUnsafeMethods: true);
                options.Retry.MaxRetryAttempts = 1;
                options.Retry.Delay = TimeSpan.FromMilliseconds(5);
                options.Retry.UseJitter = false;
            });

        await using ServiceProvider provider = services.BuildServiceProvider();
        IHttpClientFactory factory = provider.GetRequiredService<IHttpClientFactory>();
        using HttpClient client = factory.CreateClient("timeout-probe");

        using HttpRequestMessage post = new(HttpMethod.Post, new Uri("https://bench.example.test/slow"));
        await Assert.ThrowsAsync<TimeoutRejectedException>(() => client.SendAsync(post, ct));
        Assert.True(observedCancellation, "Expected attempt timeout to cancel the downstream handler's CancellationToken.");
    }

    [Fact]
    public async Task AddKernStandardResilience_CircuitBreaker_OpensAfterRepeatedFailures()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int handlerCalls = 0;

        ServiceCollection services = new();
        services.AddHttpClient("breaker-probe")
            .ConfigurePrimaryHttpMessageHandler(() => new AlwaysFailHandler(() => Interlocked.Increment(ref handlerCalls)))
            .AddKernStandardResilience(static options =>
            {
                options.Retry.MaxRetryAttempts = 1;
                options.Retry.Delay = TimeSpan.FromMilliseconds(1);
                options.Retry.UseJitter = false;
                options.Retry.DisableForUnsafeHttpMethods();
                options.CircuitBreaker.MinimumThroughput = 4;
                options.CircuitBreaker.FailureRatio = 1.0;
                options.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(30);
                options.CircuitBreaker.BreakDuration = TimeSpan.FromSeconds(30);
            });

        await using ServiceProvider provider = services.BuildServiceProvider();
        IHttpClientFactory factory = provider.GetRequiredService<IHttpClientFactory>();
        using HttpClient client = factory.CreateClient("breaker-probe");
        Uri target = new("https://bench.example.test/failing");

        for (int i = 0; i < 4; i++)
        {
            using HttpRequestMessage req = new(HttpMethod.Post, target);
            using HttpResponseMessage resp = await client.SendAsync(req, ct);
            Assert.Equal(HttpStatusCode.InternalServerError, resp.StatusCode);
        }

        int callsBeforeOpen = Volatile.Read(ref handlerCalls);
        Assert.Equal(4, callsBeforeOpen);

        using HttpRequestMessage blockedReq = new(HttpMethod.Post, target);
        await Assert.ThrowsAsync<BrokenCircuitException>(() => client.SendAsync(blockedReq, ct));
        Assert.Equal(callsBeforeOpen, Volatile.Read(ref handlerCalls));
    }

    private sealed class FastOkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
    }

    private sealed class FailFirstPerHeaderHandler(Action onAttempt) : HttpMessageHandler
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _seen = new(StringComparer.Ordinal);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            onAttempt();
            string id = request.Headers.GetValues("X-Request-Id").First();
            int count = _seen.AddOrUpdate(id, 1, static (_, existing) => existing + 1);
            HttpStatusCode status = count == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK;
            return Task.FromResult(new HttpResponseMessage(status));
        }
    }

    private sealed class HangingHandler(Action onCanceled) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                onCanceled();
                throw;
            }
        }
    }

    private sealed class AlwaysFailHandler(Action onCall) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            onCall();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        }
    }
}
