using System.Net;
using System.Text;
using System.Text.Json;
using Kern.Core;
using Kern.Core.Notifications;
using Kern.Core.Notifications.Sms;
using Kern.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public sealed class SmsNotificationTests
{
    private const string _testRecipientPhone = "+14155550100";
    private const string _testSenderPhone = "+14155550199";
    private const string _testApiKey = "sk-sms-super-secret-token-9999";

    private static readonly string[] _smsOnlyChannels = [SmsNotificationChannel.ChannelName];
    private static readonly string[] _routeListArgs = ["route:list"];

    [Theory]
    [InlineData("+14155550100", true)]
    [InlineData("+442079460958", true)]
    [InlineData("+61491570156", true)]
    [InlineData("+12", true)]
    [InlineData("+123456789012345", true)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("14155550100", false)]
    [InlineData("+014155550100", false)]
    [InlineData("+1", false)]
    [InlineData("+1234567890123456", false)]
    [InlineData("+1-415-555-0100", false)]
    [InlineData("+1 415 555 0100", false)]
    [InlineData("+1415abc0100", false)]
    public void IsValidE164_ValidatesStrictFormat(string phoneNumber, bool expected)
    {
        Assert.Equal(expected, KernSmsValidator.IsValidE164(phoneNumber));
    }

    [Fact]
    public void Validator_RejectsUnknownDriverAndInvalidOptionsWithoutEchoingSecrets()
    {
        KernSmsOptions unknownDriver = new()
        {
            Driver = "carrier-pigeon",
            DefaultFrom = "not-a-phone-5551234",
            Timeout = TimeSpan.Zero,
            MaxBodyLength = 0,
        };

        KernStartupException ex = Assert.Throws<KernStartupException>(() => KernSmsValidator.Validate(unknownDriver));
        Assert.Equal(4, ex.Errors.Count);
        Assert.Contains("carrier-pigeon", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("not-a-phone-5551234", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validator_HttpApiDriver_RequiresHttpsEndpointAndApiKeyWithoutEchoingSecrets()
    {
        KernSmsOptions insecureOptions = new()
        {
            Driver = KernSmsOptions.HttpApiDriver,
            HttpEndpoint = new Uri("http://user:secretpass@sms.example.test/send", UriKind.Absolute),
            HttpApiKey = "   ",
            HttpAuthHeader = "Bad Header",
            HttpAuthScheme = "Bad Scheme",
        };

        KernStartupException ex = Assert.Throws<KernStartupException>(() => KernSmsValidator.Validate(insecureOptions));
        Assert.Equal(5, ex.Errors.Count);
        Assert.DoesNotContain("secretpass", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("sms.example.test", ex.Message, StringComparison.Ordinal);

        KernSmsOptions embeddedCreds = new()
        {
            Driver = KernSmsOptions.HttpApiDriver,
            HttpEndpoint = new Uri("https://user:secretpass@sms.example.test/send", UriKind.Absolute),
            HttpApiKey = "bad\r\nsecret-token",
        };

        KernStartupException credsEx = Assert.Throws<KernStartupException>(() => KernSmsValidator.Validate(embeddedCreds));
        Assert.Equal(2, credsEx.Errors.Count);
        Assert.DoesNotContain("secretpass", credsEx.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-token", credsEx.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InMemorySmsTransport_SendsValidatesAppliesDefaultFromAndClears()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider time = new(new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero));
        KernSmsOptions options = new()
        {
            DefaultFrom = _testSenderPhone,
            MaxBodyLength = 160,
        };
        InMemorySmsTransport transport = new(options, time);

        SmsSendResult result = await transport.SendAsync(
            new SmsMessage(
                $" {_testRecipientPhone} ",
                "Your verification code is 482910",
                Metadata: new Dictionary<string, string>(StringComparer.Ordinal) { ["flow"] = "mfa" }),
            ct);

        Assert.Equal(KernSmsOptions.InMemoryDriver, result.Provider);
        Assert.StartsWith("sms-inmem-", result.MessageId, StringComparison.Ordinal);

        SmsMessage recorded = Assert.Single(transport.SentMessages);
        Assert.Equal(_testRecipientPhone, recorded.To);
        Assert.Equal(_testSenderPhone, recorded.From);
        Assert.Equal("Your verification code is 482910", recorded.Body);
        Assert.NotNull(recorded.Metadata);
        Assert.Equal("mfa", recorded.Metadata["flow"]);

        ArgumentException badTo = await Assert.ThrowsAsync<ArgumentException>(() =>
            transport.SendAsync(new SmsMessage("555-0100-secret", "Hello"), ct));
        Assert.DoesNotContain("555-0100-secret", badTo.Message, StringComparison.Ordinal);

        string oversizedBody = new('x', 161);
        ArgumentException tooLong = await Assert.ThrowsAsync<ArgumentException>(() =>
            transport.SendAsync(new SmsMessage(_testRecipientPhone, oversizedBody), ct));
        Assert.DoesNotContain(oversizedBody, tooLong.Message, StringComparison.Ordinal);

        transport.Clear();
        Assert.Empty(transport.SentMessages);
    }

    [Fact]
    public async Task HttpApiSmsTransport_PostsJsonPayloadWithAuthHeaderAndParsesMessageId()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string? capturedAuth = null;
        string? capturedBody = null;
        Uri? capturedUri = null;

        using StubHttpClientFactory httpFactory = new(async (request, token) =>
        {
            capturedUri = request.RequestUri;
            capturedAuth = request.Headers.TryGetValues("Authorization", out IEnumerable<string>? values)
                ? string.Join(",", values)
                : null;
            capturedBody = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(token);

            return new HttpResponseMessage(HttpStatusCode.Accepted)
            {
                Content = new StringContent("""{"id":"msg_98765"}""", Encoding.UTF8, "application/json"),
            };
        });

        KernSmsOptions options = new()
        {
            Driver = KernSmsOptions.HttpApiDriver,
            DefaultFrom = _testSenderPhone,
            HttpEndpoint = new Uri("https://sms.example.test/v1/messages", UriKind.Absolute),
            HttpApiKey = _testApiKey,
        };

        HttpApiSmsTransport transport = new(options, httpFactory, new FakeTimeProvider());
        SmsSendResult result = await transport.SendAsync(
            new SmsMessage(
                _testRecipientPhone,
                "Deploy succeeded",
                Metadata: new Dictionary<string, string>(StringComparer.Ordinal) { ["env"] = "prod" }),
            ct);

        Assert.Equal("msg_98765", result.MessageId);
        Assert.Equal(KernSmsOptions.HttpApiDriver, result.Provider);
        Assert.Equal(options.HttpEndpoint, capturedUri);
        Assert.Equal($"Bearer {_testApiKey}", capturedAuth);
        Assert.NotNull(capturedBody);

        using JsonDocument payload = JsonDocument.Parse(capturedBody);
        Assert.Equal(_testSenderPhone, payload.RootElement.GetProperty("from").GetString());
        Assert.Equal(_testRecipientPhone, payload.RootElement.GetProperty("to").GetString());
        Assert.Equal("Deploy succeeded", payload.RootElement.GetProperty("body").GetString());
        Assert.Equal("prod", payload.RootElement.GetProperty("metadata").GetProperty("env").GetString());
    }

    [Fact]
    public async Task HttpApiSmsTransport_NonSuccessStatusThrowsRedactedInvalidOperationException()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string sensitiveBody = "OTP-SECRET-883920";

        using StubHttpClientFactory httpFactory = new((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent(
                    $$"""{"error":"rate limited for {{_testRecipientPhone}} with key {{_testApiKey}}"}""",
                    Encoding.UTF8,
                    "application/json"),
            }));

        KernSmsOptions options = new()
        {
            Driver = KernSmsOptions.HttpApiDriver,
            DefaultFrom = _testSenderPhone,
            HttpEndpoint = new Uri("https://sms.example.test/v1/messages", UriKind.Absolute),
            HttpApiKey = _testApiKey,
        };

        HttpApiSmsTransport transport = new(options, httpFactory, new FakeTimeProvider());
        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            transport.SendAsync(new SmsMessage(_testRecipientPhone, sensitiveBody), ct));

        Assert.Contains("429", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_testRecipientPhone, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_testSenderPhone, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(sensitiveBody, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_testApiKey, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SmsNotificationChannel_IntegratesWithKernNotifierAndRedactsLogs()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider time = new(new DateTimeOffset(2026, 6, 15, 9, 30, 0, TimeSpan.Zero));
        CapturingLogger<SmsNotificationChannel> logger = new();

        ServiceCollection services = new();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(time);
        services.AddSingleton<ILogger<SmsNotificationChannel>>(logger);
        services.AddKernNotificationsCore(static options => options.UseJobsQueue = false);
        services.AddKernSms(static sms => sms.DefaultFrom = _testSenderPhone);

        await using ServiceProvider provider = services.BuildServiceProvider();
        await using AsyncServiceScope scope = provider.CreateAsyncScope();

        IKernNotifier notifier = scope.ServiceProvider.GetRequiredService<IKernNotifier>();
        InMemorySmsTransport transport = provider.GetRequiredService<InMemorySmsTransport>();
        KernSmsAssertions assertions = new(transport);

        // 1. Explicit sms.to + sms.body via envelope Data
        NotificationDispatchResult dataDispatch = await notifier.SendNowAsync(
            new NotificationEnvelope(
                Guid.CreateVersion7(),
                new NotificationRecipient("user-42"),
                "security.alert",
                "Security Alert",
                "Fallback body",
                data: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [SmsNotificationChannel.ToDataKey] = _testRecipientPhone,
                    [SmsNotificationChannel.BodyDataKey] = "Sign-in code 123456",
                }),
            _smsOnlyChannels,
            ct);

        NotificationChannelResult channelResult = Assert.Single(dataDispatch.Channels);
        Assert.Equal(SmsNotificationChannel.ChannelName, channelResult.Channel);
        Assert.Equal(NotificationDeliveryStatus.Delivered, channelResult.Status);

        SmsMessage first = assertions.AssertSentTo(_testRecipientPhone);
        Assert.Equal("Sign-in code 123456", first.Body);
        Assert.Equal(_testSenderPhone, first.From);

        // Verify logs never contain raw phone numbers or SMS body (Rule 14)
        string logEntry = Assert.Single(logger.Messages);
        Assert.DoesNotContain(_testRecipientPhone, logEntry, StringComparison.Ordinal);
        Assert.DoesNotContain("123456", logEntry, StringComparison.Ordinal);
        Assert.Contains(KernSmsValidator.ComputePhoneHash(_testRecipientPhone), logEntry, StringComparison.Ordinal);

        // 2. Fallback to Recipient.UserId when E.164 and envelope.Body when sms.body is omitted
        const string secondPhone = "+442079460958";
        _ = await notifier.SendNowAsync(
            new NotificationEnvelope(
                Guid.CreateVersion7(),
                new NotificationRecipient(secondPhone),
                "billing.paid",
                "Invoice Paid",
                "Invoice #42 paid"),
            _smsOnlyChannels,
            ct);

        assertions.AssertSentCount(2);
        SmsMessage second = assertions.AssertSent(static m => m.Body == "Invoice #42 paid");
        Assert.Equal(secondPhone, second.To);

        // 3. Rejects non-E.164 recipient without echoing raw value
        ArgumentException invalidRecipient = await Assert.ThrowsAsync<ArgumentException>(() =>
            notifier.SendNowAsync(
                new NotificationEnvelope(
                    Guid.CreateVersion7(),
                    new NotificationRecipient("not-a-phone-user-99"),
                    "billing.paid",
                    "Invoice Paid",
                    "Body"),
                _smsOnlyChannels,
                ct));
        Assert.DoesNotContain("not-a-phone-user-99", invalidRecipient.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task KernSmsPackage_RegistersInMemoryAndHttpApiDriversViaKernOptions()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // Invalid driver fails fast during KernApp startup validation
        KernOptions badOptions = new()
        {
            AppName = "SMS Bad Driver",
            EnableStaticAssets = false,
            Packages =
            {
                new KernSmsPackage(static sms => sms.Driver = "unsupported-driver"),
            },
        };

        KernStartupException startupEx = await Assert.ThrowsAsync<KernStartupException>(() =>
            KernApp.RunAsync(_routeListArgs, badOptions, ct));
        Assert.Contains("unsupported-driver", startupEx.Message, StringComparison.Ordinal);

        // Valid http-api driver registers HttpApiSmsTransport + SmsNotificationChannel
        ServiceCollection httpServices = new();
        httpServices.AddLogging();
        httpServices.AddKernSms(static sms =>
        {
            sms.Driver = KernSmsOptions.HttpApiDriver;
            sms.HttpEndpoint = new Uri("https://sms.example.test/v1/send", UriKind.Absolute);
            sms.HttpApiKey = _testApiKey;
        });

        await using ServiceProvider httpProvider = httpServices.BuildServiceProvider();
        ISmsTransport httpTransport = httpProvider.GetRequiredService<ISmsTransport>();
        Assert.IsType<HttpApiSmsTransport>(httpTransport);
        Assert.Contains(
            httpProvider.GetServices<INotificationChannel>(),
            static c => c is SmsNotificationChannel);
    }

    [Fact]
    public async Task KernSmsAssertions_ThrowsKernAssertionExceptionWithoutLeakingPhoneNumbers()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        InMemorySmsTransport transport = new();
        KernSmsAssertions assertions = new(transport);

        assertions.AssertNothingSent();
        assertions.AssertSentCount(0);

        _ = Assert.Throws<KernAssertionException>(() => assertions.AssertSent());

        KernAssertionException missingTo = Assert.Throws<KernAssertionException>(() =>
            assertions.AssertSentTo(_testRecipientPhone));
        Assert.DoesNotContain(_testRecipientPhone, missingTo.Message, StringComparison.Ordinal);

        _ = await transport.SendAsync(new SmsMessage(_testRecipientPhone, "Hello"), ct);

        assertions.AssertSentCount(1);
        _ = Assert.Throws<KernAssertionException>(() => assertions.AssertNothingSent());
        _ = Assert.Throws<KernAssertionException>(() => assertions.AssertSentCount(2));
        _ = Assert.Throws<KernAssertionException>(() => assertions.AssertSent(static m => m.Body == "Nope"));

        assertions.Clear();
        assertions.AssertNothingSent();
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly Lock _gate = new();
        private readonly List<string> _messages = [];

        public IReadOnlyList<string> Messages
        {
            get
            {
                lock (_gate)
                {
                    return [.. _messages];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            string formatted = formatter(state, exception);
            lock (_gate)
            {
                _messages.Add(formatted);
            }
        }
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory, IDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly IHttpClientFactory _inner;
        private readonly StubHandler _handler;

        public StubHttpClientFactory(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = new StubHandler(handler);
            ServiceCollection services = new();
            _ = services.AddHttpClient(HttpApiSmsTransport.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => _handler);
            _provider = services.BuildServiceProvider();
            _inner = _provider.GetRequiredService<IHttpClientFactory>();
        }

        public HttpClient CreateClient(string name) => _inner.CreateClient(name);

        public void Dispose()
        {
            _provider.Dispose();
            _handler.Dispose();
        }
    }

    private sealed class StubHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
