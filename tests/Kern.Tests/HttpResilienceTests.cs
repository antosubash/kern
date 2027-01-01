using System.Net;
using Kern.Core.Http;
using Kern.Core.Notifications.Sms;
using Kern.Core.Webhooks;
using Kern.Jobs.Webhooks;
using Kern.Mail;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;

namespace Kern.Tests;

public sealed class HttpResilienceTests
{
    [Fact]
    public async Task AddKernStandardResilience_RetriesTransientGetFailureAndSucceeds()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int attempts = 0;

        ServiceCollection services = new();
        services.AddHttpClient("resilience-probe")
            .ConfigurePrimaryHttpMessageHandler(() => new StubMessageHandler(_ =>
            {
                int current = Interlocked.Increment(ref attempts);
                return current == 1
                    ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") };
            }))
            .AddKernStandardResilience(static options =>
            {
                options.Retry.Delay = TimeSpan.FromMilliseconds(5);
                options.Retry.UseJitter = false;
            });

        await using ServiceProvider provider = services.BuildServiceProvider();
        IHttpClientFactory factory = provider.GetRequiredService<IHttpClientFactory>();
        using HttpClient client = factory.CreateClient("resilience-probe");

        using HttpResponseMessage response = await client.GetAsync(new Uri("https://example.test/health"), ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, Volatile.Read(ref attempts));
    }

    [Fact]
    public async Task AddKernStandardResilience_DisableForUnsafeHttpMethods_DoesNotRetryPost()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int attempts = 0;

        ServiceCollection services = new();
        services.AddHttpClient("unsafe-probe")
            .ConfigurePrimaryHttpMessageHandler(() => new StubMessageHandler(_ =>
            {
                Interlocked.Increment(ref attempts);
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }))
            .AddKernStandardResilience(static options =>
            {
                options.Retry.Delay = TimeSpan.FromMilliseconds(5);
                options.Retry.UseJitter = false;
                options.Retry.DisableForUnsafeHttpMethods();
            });

        await using ServiceProvider provider = services.BuildServiceProvider();
        IHttpClientFactory factory = provider.GetRequiredService<IHttpClientFactory>();
        using HttpClient client = factory.CreateClient("unsafe-probe");

        using HttpRequestMessage post = new(HttpMethod.Post, new Uri("https://example.test/hook"));
        using HttpResponseMessage response = await client.SendAsync(post, ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(1, Volatile.Read(ref attempts));
    }

    [Fact]
    public async Task Subsystems_SmsMailAndWebhooks_ResolveResilientHttpClients()
    {
        ServiceCollection services = new();
        services.AddKernSms(static sms =>
        {
            sms.Driver = KernSmsOptions.HttpApiDriver;
            sms.DefaultFrom = "+14155550100";
            sms.HttpEndpoint = new Uri("https://sms.example.test/v1/messages");
            sms.HttpApiKey = "test-api-key";
        });
        services.AddKernMail(static mail =>
        {
            mail.DefaultFrom = new KernMailAddress("noreply@example.test", "Test");
            mail.HttpApi = new KernHttpMailOptions
            {
                Endpoint = new Uri("https://mail.example.test/v1/send"),
                ApiKey = "test-mail-key",
            };
        });
        services.AddKernWebhooks();

        await using ServiceProvider provider = services.BuildServiceProvider();
        IHttpClientFactory factory = provider.GetRequiredService<IHttpClientFactory>();

        using HttpClient smsClient = factory.CreateClient(HttpApiSmsTransport.HttpClientName);
        using HttpClient mailClient = factory.CreateClient(KernHttpMailOptions.DefaultHttpClientName);
        using HttpClient webhookClient = factory.CreateClient(WebhookDefaults.HttpClientName);

        Assert.NotNull(smsClient);
        Assert.NotNull(mailClient);
        Assert.NotNull(webhookClient);
    }

    private sealed class StubMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
