using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using Kern.Core;
using Kern.Core.Diagnostics;
using Kern.Jobs;
using Kern.Jobs.Worker;
using Kern.Mail;
using Kern.Mail.Rendering;
using Kern.Mail.Transports;
using Kern.Playground.Components.Mail;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Spectre.Console.Testing;

namespace Kern.Tests;

public sealed class MailValidationAndCliTests
{
    private const string _secretSmtpPassword = "super-secret-smtp-pass-987";
    private const string _secretApiKey = "re_live_secret_token_654";
    private const string _sensitiveRecipient = "private.person@example.com";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly string[] _mailInfoArgs = ["mail:info"];
    private static readonly string[] _mailInfoBadArgs = ["mail:info", "--unknown"];
    private static readonly string[] _mailTestDirectArgs = ["mail:test", "--to", _sensitiveRecipient];
    private static readonly string[] _mailTestQueueArgs = ["mail:test", "--to", _sensitiveRecipient, "--queue"];
    private static readonly string[] _mailTestMissingToArgs = ["mail:test"];
    private static readonly string[] _mailTestBadAddressArgs = ["mail:test", "--to", "not-an-email"];
    private static readonly string[] _mailTestInjectedArgs = ["mail:test", "--to", "a@example.com\r\nBcc: evil@example.com"];
    private static readonly string[] _mailTestUnknownArgs = ["mail:test", "--to", "a@example.com", "--bogus"];

    [Fact]
    public void Validator_AggregatesMultipleStartupErrorsWithoutLeakingSecrets()
    {
        KernMailOptions invalid = new()
        {
            DefaultFrom = new KernMailAddress("not-an-email", "Bad\r\nName"),
            QueueName = "UPPER_QUEUE",
            MaxAttempts = 0,
            Backoff = [TimeSpan.FromSeconds(-1)],
            JobTimeout = TimeSpan.Zero,
            MaxRecipientsPerMessage = 0,
            MaxSubjectLength = 2000,
            MaxBodyBytes = 100,
            MaxAttachments = 100,
            MaxAttachmentBytes = 100,
            Smtp = new KernSmtpOptions
            {
                Host = "   ",
                Port = 70000,
                Username = "user-only",
                Password = null,
                Timeout = TimeSpan.Zero,
            },
            HttpApi = new KernHttpMailOptions
            {
                Endpoint = new Uri($"https://user:{_secretSmtpPassword}@api.example.test/emails"),
                ApiKey = $"bad\r\n{_secretApiKey}",
                AuthHeaderName = "Bad Header",
                Timeout = TimeSpan.Zero,
                HttpClientName = "   ",
            },
        };

        KernStartupException ex = Assert.Throws<KernStartupException>(() => KernMailValidator.Validate(invalid));

        Assert.Contains(ex.Errors, static e => e.Contains("DefaultFrom.Address", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("DefaultFrom.DisplayName", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("QueueName", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("MaxAttempts", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("Backoff", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("JobTimeout", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("at most one mail transport", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("Smtp.Host", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("Smtp.Port", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("Smtp.Username", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("HttpApi.Endpoint", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("HttpApi.ApiKey", StringComparison.Ordinal));
        Assert.DoesNotContain(_secretSmtpPassword, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_secretApiKey, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void KernMailPackage_FailsStartupWhenKernJobsPackageIsMissing()
    {
        KernOptions options = new()
        {
            AppName = "Missing Jobs",
            EnableStaticAssets = false,
        };
        options.Packages.Add(new KernMailPackage(static mail =>
        {
            mail.DefaultFrom = new KernMailAddress("noreply@example.com");
        }));

        KernStartupException ex = Assert.Throws<KernStartupException>(() => KernApp.Build([], options));
        Assert.Contains(ex.Errors, static e => e.Contains("KernJobsPackage is not installed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RazorMailTemplateRenderer_RendersBlazorSsrComponentEscapesHtmlAndGeneratesPlainText()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ServiceCollection services = new();
        services.AddLogging();
        services.AddKernMail(static mail =>
        {
            mail.DefaultFrom = new KernMailAddress("noreply@example.com", "Kern Playground");
        });

        await using ServiceProvider provider = services.BuildServiceProvider();
        IKernMailTemplateRenderer renderer = provider.GetRequiredService<IKernMailTemplateRenderer>();

        string html = await renderer.RenderAsync<TaskCreatedEmail>(
            new Dictionary<string, object?>
            {
                ["TaskId"] = 42,
                ["TaskTitle"] = "Ship <Kern.Mail> & verify",
                ["Notes"] = "Includes Razor SSR templates",
            },
            ct);

        Assert.Contains("#42", html, StringComparison.Ordinal);
        Assert.Contains("Ship &lt;Kern.Mail&gt; &amp; verify", html, StringComparison.Ordinal);
        Assert.Contains("Includes Razor SSR templates", html, StringComparison.Ordinal);

        string plainText = HtmlToPlainTextConverter.Convert(html);
        Assert.Contains("New Task Created", plainText, StringComparison.Ordinal);
        Assert.Contains("Ship <Kern.Mail> & verify", plainText, StringComparison.Ordinal);
        Assert.DoesNotContain("<strong>", plainText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Mailer_QueuedTemplateDispatch_DeliversViaKernJobsAndEmitsRedactedTelemetry()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using ActivitySource testRootSource = new("Kern.Tests.MailTelemetry");
        using ActivityListener testRootListener = new()
        {
            ShouldListenTo = source => ReferenceEquals(source, testRootSource),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(testRootListener);

        using Activity? testRoot = testRootSource.StartActivity("mail-telemetry-test");
        Assert.NotNull(testRoot);
        ActivityTraceId traceId = testRoot.TraceId;

        ConcurrentBag<Activity> activities = [];
        ConcurrentBag<(string Instrument, KeyValuePair<string, object?>[] Tags)> measurements = [];

        using ActivityListener activityListener = new()
        {
            ShouldListenTo = static source => source.Name == KernDiagnostics.MailName,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.TraceId == traceId)
                {
                    activities.Add(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(activityListener);

        using MeterListener meterListener = new();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == KernDiagnostics.MailName)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
            measurements.Add((instrument.Name, tags.ToArray())));
        meterListener.SetMeasurementEventCallback<double>((instrument, _, tags, _) =>
            measurements.Add((instrument.Name, tags.ToArray())));
        meterListener.Start();

        FakeTimeProvider clock = new(_fixedNow);
        KernOptions options = new()
        {
            AppName = "Mail Queue Test",
            EnableStaticAssets = false,
            ConfigureServices = services => services.AddSingleton<TimeProvider>(clock),
        };
        options.Packages.Add(new KernJobsPackage());
        options.Packages.Add(new KernMailPackage(static mail =>
        {
            mail.DefaultFrom = new KernMailAddress("noreply@example.com", "Kern App");
        }));

        await using WebApplication app = KernApp.Build([], options);
        InMemoryMailTransport transport = app.Services.GetRequiredService<InMemoryMailTransport>();

        await using (AsyncServiceScope scope = app.Services.CreateAsyncScope())
        {
            IKernMailer mailer = scope.ServiceProvider.GetRequiredService<IKernMailer>();
            QueueEnqueueResult queued = await mailer.SendTemplateAsync<TaskCreatedEmail>(
                new KernMailTemplateMessage
                {
                    To = [new KernMailAddress(_sensitiveRecipient, "Private Person")],
                    Subject = "Secret Reset 12345",
                },
                new Dictionary<string, object?>
                {
                    ["TaskId"] = 7,
                    ["TaskTitle"] = "Queued Mail Task",
                    ["Notes"] = "Secret body token xyz",
                },
                cancellationToken: ct);

            Assert.True(queued.Enqueued);
            Assert.Empty(transport.SentMessages);
        }

        KernQueueWorker worker = app.Services.GetRequiredService<KernQueueWorker>();
        int processed = await worker.ProcessOnceAsync(cancellationToken: ct);

        Assert.Equal(1, processed);
        KernMailMessage delivered = Assert.Single(transport.SentMessages);
        Assert.Equal("noreply@example.com", delivered.From?.Address);
        Assert.Equal(_sensitiveRecipient, delivered.To[0].Address);
        Assert.Contains("Queued Mail Task", delivered.HtmlBody, StringComparison.Ordinal);
        Assert.Contains("Queued Mail Task", delivered.TextBody, StringComparison.Ordinal);

        // Verify Rule 14 redaction on telemetry activities and metrics
        Activity mailActivity = Assert.Single(activities, static a => a.OperationName == "kern.mail.send");
        Assert.Equal("in-memory", mailActivity.GetTagItem("kern.mail.transport"));
        Assert.Equal("queued", mailActivity.GetTagItem("kern.mail.mode"));
        foreach (KeyValuePair<string, object?> tag in mailActivity.TagObjects)
        {
            string tagText = tag.Value?.ToString() ?? string.Empty;
            Assert.DoesNotContain(_sensitiveRecipient, tagText, StringComparison.Ordinal);
            Assert.DoesNotContain("Secret Reset", tagText, StringComparison.Ordinal);
            Assert.DoesNotContain("xyz", tagText, StringComparison.Ordinal);
        }

        Assert.Contains(measurements, static m => m.Instrument == "kern.mail.sent");
        Assert.Contains(measurements, static m => m.Instrument == "kern.mail.duration");
    }

    [Fact]
    public async Task Playground_PostApiTasks_EnqueuesRazorRenderedEmailViaKernJobs()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using WebApplicationFactory<Program> factory = new();
        using HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
        });

        using HttpResponseMessage response = await client.PostAsJsonAsync(
            new Uri("/api/tasks", UriKind.Relative),
            new { title = "Verify Kern.Mail in Playground", notes = "Sent via Razor SSR" },
            ct);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        KernQueueWorker worker = factory.Services.GetRequiredService<KernQueueWorker>();
        int processed = await worker.ProcessOnceAsync(cancellationToken: ct);
        Assert.True(processed >= 2); // AuditTaskCreatedJob + SendMailJob

        InMemoryMailTransport transport = factory.Services.GetRequiredService<InMemoryMailTransport>();
        KernMailMessage sent = Assert.Single(transport.SentMessages);
        Assert.Equal("noreply@kern.playground.local", sent.From?.Address);
        Assert.Equal("tasks@kern.playground.local", sent.To[0].Address);
        Assert.Contains("Verify Kern.Mail in Playground", sent.HtmlBody, StringComparison.Ordinal);
        Assert.Contains("Sent via Razor SSR", sent.TextBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MailCliCommands_InfoAndTestWorkAndRefuseInvalidArguments()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        static KernOptions CreateOptions(TestConsole console) => new()
        {
            AppName = "Mail CLI Test",
            EnableStaticAssets = false,
            Console = console,
            Packages =
            {
                new KernJobsPackage(),
                new KernMailPackage(static mail =>
                {
                    mail.DefaultFrom = new KernMailAddress("noreply@example.com", "Kern CLI");
                }),
            },
        };

        // mail:info
        using TestConsole infoConsole = new();
        int infoCode = await KernApp.RunAsync(_mailInfoArgs, CreateOptions(infoConsole), ct);
        Assert.Equal(0, infoCode);
        Assert.Contains("in-memory", infoConsole.Output, StringComparison.Ordinal);
        Assert.Contains("configured (redacted)", infoConsole.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("noreply@example.com", infoConsole.Output, StringComparison.Ordinal);

        // mail:info rejects unknown args
        using TestConsole infoBadConsole = new();
        Assert.Equal(1, await KernApp.RunAsync(_mailInfoBadArgs, CreateOptions(infoBadConsole), ct));

        // mail:test direct send (redacted output)
        using TestConsole testDirectConsole = new();
        int directCode = await KernApp.RunAsync(_mailTestDirectArgs, CreateOptions(testDirectConsole), ct);
        Assert.Equal(0, directCode);
        Assert.Contains("Sent test email via in-memory", testDirectConsole.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(_sensitiveRecipient, testDirectConsole.Output, StringComparison.Ordinal);

        // mail:test --queue
        using TestConsole testQueueConsole = new();
        int queueCode = await KernApp.RunAsync(_mailTestQueueArgs, CreateOptions(testQueueConsole), ct);
        Assert.Equal(0, queueCode);
        Assert.Contains("Queued test email on default", testQueueConsole.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(_sensitiveRecipient, testQueueConsole.Output, StringComparison.Ordinal);

        // mail:test rejects missing --to, malformed address, CRLF injection, and unknown options
        string[][] badInvocations =
        [
            _mailTestMissingToArgs,
            _mailTestBadAddressArgs,
            _mailTestInjectedArgs,
            _mailTestUnknownArgs,
        ];

        foreach (string[] badArgs in badInvocations)
        {
            using TestConsole badConsole = new();
            Assert.Equal(1, await KernApp.RunAsync(badArgs, CreateOptions(badConsole), ct));
        }

        // mail:info with SMTP redacts credentials
        using TestConsole smtpInfoConsole = new();
        KernOptions smtpOptions = new()
        {
            AppName = "SMTP Info Test",
            EnableStaticAssets = false,
            Console = smtpInfoConsole,
            Packages =
            {
                new KernJobsPackage(),
                new KernMailPackage(static mail =>
                {
                    mail.DefaultFrom = new KernMailAddress("noreply@example.com");
                    mail.UseSmtp(static smtp =>
                    {
                        smtp.Host = "smtp.example.test";
                        smtp.Port = 587;
                        smtp.Username = "smtp-user";
                        smtp.Password = _secretSmtpPassword;
                    });
                }),
            },
        };

        Assert.Equal(0, await KernApp.RunAsync(_mailInfoArgs, smtpOptions, ct));
        Assert.Contains("smtp.example.test:587", smtpInfoConsole.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(_secretSmtpPassword, smtpInfoConsole.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("smtp-user", smtpInfoConsole.Output, StringComparison.Ordinal);
    }
}
