using System.Net;
using Kern.Core;
using Kern.Core.Notifications.Sms;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Tests;

public sealed class SmsBenchmarkAndStressTests
{
    [Fact]
    public void Validator_RejectsUnicodeDigitsAndReservedAuthHeadersAndCollectsAllErrors()
    {
        Assert.False(KernSmsValidator.IsValidE164("+1\u0662\u0663\u0664\u0665")); // Arabic-Indic digits
        Assert.False(KernSmsValidator.IsValidE164("+1\uFF11\uFF12\uFF13\uFF14")); // Fullwidth digits

        KernSmsOptions bad = new()
        {
            Driver = KernSmsOptions.HttpApiDriver,
            HttpEndpoint = new Uri("http://user:pass@sms.example.test/send"),
            HttpApiKey = "test-key",
            HttpAuthHeader = "Content-Type",
        };

        KernStartupException ex = Assert.Throws<KernStartupException>(() => KernSmsValidator.Validate(bad));
        Assert.Contains(ex.Errors, static e => e.Contains("HTTPS", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("credentials", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("reserved", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HttpApiSmsTransport_StalledBodyThrowsTimeoutExceptionAndOversizedBodyIsCapped()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        KernSmsOptions timeoutOptions = new()
        {
            Driver = KernSmsOptions.HttpApiDriver,
            HttpEndpoint = new Uri("https://sms.example.test/send"),
            HttpApiKey = "secret-key",
            Timeout = TimeSpan.FromMilliseconds(50),
        };

        ServiceCollection stalledServices = new();
        _ = stalledServices.AddHttpClient(HttpApiSmsTransport.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(static () => new StalledBodyHandler());
        await using ServiceProvider stalledSp = stalledServices.BuildServiceProvider();
        HttpApiSmsTransport stalledTransport = new(timeoutOptions, stalledSp.GetRequiredService<IHttpClientFactory>());
        _ = await Assert.ThrowsAsync<TimeoutException>(
            () => stalledTransport.SendAsync(new SmsMessage("+14155550199", "hello"), ct));

        KernSmsOptions okOptions = new()
        {
            Driver = KernSmsOptions.HttpApiDriver,
            HttpEndpoint = new Uri("https://sms.example.test/send"),
            HttpApiKey = "secret-key",
            Timeout = TimeSpan.FromSeconds(5),
        };
        ServiceCollection hugeServices = new();
        _ = hugeServices.AddHttpClient(HttpApiSmsTransport.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(static () => new HugeBodyHandler());
        await using ServiceProvider hugeSp = hugeServices.BuildServiceProvider();
        HttpApiSmsTransport hugeTransport = new(okOptions, hugeSp.GetRequiredService<IHttpClientFactory>());
        SmsSendResult result = await hugeTransport.SendAsync(new SmsMessage("+14155550199", "hello"), ct);
        Assert.StartsWith("sms-http-", result.MessageId, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InMemorySmsTransport_ConcurrentStressAndBenchmark()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (int warmup, int iterations) = HotPathBenchmarkMetrics.GetCounts();

        InMemorySmsTransport transport = new(new KernSmsOptions { DefaultFrom = "+14155550100" });

        // Concurrent 8-worker × 200 sends = 1,600 messages, zero lost.
        const int workers = 8;
        const int perWorker = 200;
        Task[] tasks = new Task[workers];
        for (int w = 0; w < workers; w++)
        {
            int workerId = w;
            tasks[w] = Task.Run(async () =>
            {
                for (int i = 0; i < perWorker; i++)
                {
                    _ = await transport.SendAsync(new SmsMessage($"+1415555{workerId:0}{i:000}", "stress"), ct);
                }
            }, ct);
        }

        await Task.WhenAll(tasks);
        Assert.Equal(workers * perWorker, transport.SentMessages.Count);
        transport.Clear();

        SmsMessage sample = new("+14155550199", "Your verification code is 123456.");
        HotPathBenchmarkMetrics.BenchmarkResult result = await HotPathBenchmarkMetrics.MeasureAsync(
            "SMS Send [InMemorySmsTransport + E.164 Validation]",
            warmup,
            iterations,
            async index =>
            {
                _ = index;
                _ = await transport.SendAsync(sample, ct);
            });

        HotPathBenchmarkMetrics.WriteResult(result);
    }

    private sealed class StalledBodyHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpResponseMessage response = new(HttpStatusCode.Accepted)
            {
                Content = new StreamContent(new StalledStream()),
            };
            return Task.FromResult(response);
        }
    }

    private sealed class StalledStream : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class HugeBodyHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // 200 KiB non-JSON body must be capped cleanly at 64 KiB without OOM or exception.
            HttpResponseMessage response = new(HttpStatusCode.OK)
            {
                Content = new StringContent(new string('A', 200_000)),
            };
            return Task.FromResult(response);
        }
    }
}
