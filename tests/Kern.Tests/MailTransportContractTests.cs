using System.Net;
using System.Text;
using System.Text.Json;
using Kern.Mail;
using Kern.Mail.Transports;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Time.Testing;
using MimeKit;
using IMailTransport = Kern.Mail.IMailTransport;

namespace Kern.Tests;

public abstract class MailTransportContractTests
{
    private const string _sensitiveAddress = "sensitive.user@example.com";
    private const string _sensitiveSubject = "Reset token 987654";
    private const string _sensitiveHeaderValue = "secret-header-value-42";

    protected static readonly DateTimeOffset FixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    protected abstract IMailTransport CreateTransport(KernMailOptions options, TimeProvider timeProvider);

    protected abstract string ExpectedTransportName { get; }

    [Fact]
    public async Task SendAsync_ValidMessage_ReturnsResultWithTimestampAndTransportName()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider clock = new(FixedNow);
        KernMailOptions options = new()
        {
            DefaultFrom = new KernMailAddress("noreply@example.com", "Kern App"),
        };

        IMailTransport transport = CreateTransport(options, clock);
        KernMailMessage message = new()
        {
            To = [new KernMailAddress("alice@example.com", "Alice")],
            Cc = [new KernMailAddress("bob@example.com")],
            Bcc = [new KernMailAddress("audit@example.com")],
            ReplyTo = new KernMailAddress("support@example.com", "Support"),
            Subject = "Welcome to Kern",
            HtmlBody = "<p>Hello <strong>Alice</strong></p>",
            TextBody = "Hello Alice",
            Headers = new Dictionary<string, string>
            {
                ["X-Kern-Category"] = "onboarding",
            },
            Attachments =
            [
                KernMailAttachment.FromBytes("welcome.txt", "text/plain", "Welcome!"u8),
            ],
        };

        MailSendResult result = await transport.SendAsync(message, ct);

        Assert.Equal(ExpectedTransportName, result.TransportName);
        Assert.Equal(FixedNow, result.SentAtUtc);
        Assert.False(string.IsNullOrWhiteSpace(result.MessageId));
    }

    [Fact]
    public async Task SendAsync_MissingSenderDefaultAndMessageFrom_ThrowsRedactedArgumentException()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        IMailTransport transport = CreateTransport(new KernMailOptions(), new FakeTimeProvider(FixedNow));

        KernMailMessage message = new()
        {
            To = [new KernMailAddress(_sensitiveAddress)],
            Subject = _sensitiveSubject,
            TextBody = "Hello",
        };

        ArgumentException ex = await Assert.ThrowsAsync<ArgumentException>(() => transport.SendAsync(message, ct));
        Assert.Contains("DefaultFrom", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_sensitiveAddress, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_sensitiveSubject, ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-an-email")]
    [InlineData("missing-tld@localhost")]
    [InlineData("double..dot@example..com")]
    [InlineData("space in@example.com")]
    [InlineData("<angle@example.com>")]
    [InlineData("victim@example.com\r\nBcc: attacker@evil.example")]
    [InlineData("victim@example.com\nX-Injected: 1")]
    public async Task SendAsync_MalformedOrInjectedRecipientAddress_ThrowsRedactedArgumentException(string badAddress)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        KernMailOptions options = new()
        {
            DefaultFrom = new KernMailAddress("noreply@example.com"),
        };
        IMailTransport transport = CreateTransport(options, new FakeTimeProvider(FixedNow));

        KernMailMessage message = new()
        {
            To = [new KernMailAddress(badAddress)],
            Subject = "Test",
            TextBody = "Hello",
        };

        ArgumentException ex = await Assert.ThrowsAsync<ArgumentException>(() => transport.SendAsync(message, ct));
        if (!string.IsNullOrWhiteSpace(badAddress))
        {
            Assert.DoesNotContain(badAddress, ex.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task SendAsync_HeaderInjectionInSubjectDisplayNameHeadersAndAttachment_IsRejectedWithoutEchoing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        KernMailOptions options = new()
        {
            DefaultFrom = new KernMailAddress("noreply@example.com"),
        };
        IMailTransport transport = CreateTransport(options, new FakeTimeProvider(FixedNow));

        // Subject CRLF injection
        KernMailMessage badSubject = new()
        {
            To = [new KernMailAddress("alice@example.com")],
            Subject = $"{_sensitiveSubject}\r\nBcc: attacker@evil.example",
            TextBody = "Hello",
        };
        ArgumentException subjectEx = await Assert.ThrowsAsync<ArgumentException>(() => transport.SendAsync(badSubject, ct));
        Assert.DoesNotContain(_sensitiveSubject, subjectEx.Message, StringComparison.Ordinal);

        // DisplayName CRLF injection
        KernMailMessage badDisplayName = new()
        {
            To = [new KernMailAddress("alice@example.com", "Alice\r\nBcc: attacker@evil.example")],
            Subject = "Hello",
            TextBody = "Hello",
        };
        ArgumentException displayEx = await Assert.ThrowsAsync<ArgumentException>(() => transport.SendAsync(badDisplayName, ct));
        Assert.DoesNotContain("attacker@evil.example", displayEx.Message, StringComparison.Ordinal);

        // Custom header value CRLF injection
        KernMailMessage badHeaderValue = new()
        {
            To = [new KernMailAddress("alice@example.com")],
            Subject = "Hello",
            TextBody = "Hello",
            Headers = new Dictionary<string, string>
            {
                ["X-Custom"] = $"{_sensitiveHeaderValue}\r\nBcc: attacker@evil.example",
            },
        };
        ArgumentException headerEx = await Assert.ThrowsAsync<ArgumentException>(() => transport.SendAsync(badHeaderValue, ct));
        Assert.DoesNotContain(_sensitiveHeaderValue, headerEx.Message, StringComparison.Ordinal);

        // Reserved header override
        KernMailMessage reservedHeader = new()
        {
            To = [new KernMailAddress("alice@example.com")],
            Subject = "Hello",
            TextBody = "Hello",
            Headers = new Dictionary<string, string>
            {
                ["Bcc"] = "attacker@evil.example",
            },
        };
        _ = await Assert.ThrowsAsync<ArgumentException>(() => transport.SendAsync(reservedHeader, ct));

        // Path traversal / CRLF in attachment filename
        KernMailMessage badAttachment = new()
        {
            To = [new KernMailAddress("alice@example.com")],
            Subject = "Hello",
            TextBody = "Hello",
            Attachments = [KernMailAttachment.FromBytes("../secret.txt", "text/plain", "hi"u8)],
        };
        _ = await Assert.ThrowsAsync<ArgumentException>(() => transport.SendAsync(badAttachment, ct));
    }

    [Fact]
    public async Task SendAsync_BlankBodyOversizedLimitsAndInvalidAttachment_AreRejected()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        KernMailOptions options = new()
        {
            DefaultFrom = new KernMailAddress("noreply@example.com"),
            MaxRecipientsPerMessage = 2,
            MaxSubjectLength = 20,
            MaxBodyBytes = 1024,
            MaxAttachments = 1,
            MaxAttachmentBytes = 1024,
        };
        IMailTransport transport = CreateTransport(options, new FakeTimeProvider(FixedNow));

        // Blank body
        _ = await Assert.ThrowsAsync<ArgumentException>(() => transport.SendAsync(
            new KernMailMessage { To = [new KernMailAddress("a@example.com")], Subject = "Hi" }, ct));

        // Too many recipients
        _ = await Assert.ThrowsAsync<ArgumentException>(() => transport.SendAsync(
            new KernMailMessage
            {
                To = [new KernMailAddress("a@example.com"), new KernMailAddress("b@example.com")],
                Cc = [new KernMailAddress("c@example.com")],
                Subject = "Hi",
                TextBody = "Body",
            }, ct));

        // Subject too long
        _ = await Assert.ThrowsAsync<ArgumentException>(() => transport.SendAsync(
            new KernMailMessage
            {
                To = [new KernMailAddress("a@example.com")],
                Subject = new string('x', 21),
                TextBody = "Body",
            }, ct));

        // Body too large
        _ = await Assert.ThrowsAsync<ArgumentException>(() => transport.SendAsync(
            new KernMailMessage
            {
                To = [new KernMailAddress("a@example.com")],
                Subject = "Hi",
                TextBody = new string('a', 1025),
            }, ct));

        // Invalid base64 attachment
        _ = await Assert.ThrowsAsync<ArgumentException>(() => transport.SendAsync(
            new KernMailMessage
            {
                To = [new KernMailAddress("a@example.com")],
                Subject = "Hi",
                TextBody = "Body",
                Attachments = [new KernMailAttachment("file.txt", "text/plain", "not-valid-base64!!!")],
            }, ct));

        // Oversized attachment
        _ = await Assert.ThrowsAsync<ArgumentException>(() => transport.SendAsync(
            new KernMailMessage
            {
                To = [new KernMailAddress("a@example.com")],
                Subject = "Hi",
                TextBody = "Body",
                Attachments = [KernMailAttachment.FromBytes("big.bin", "application/octet-stream", new byte[1025])],
            }, ct));
    }

    [Fact]
    public async Task SendAsync_HonorsCancelledToken()
    {
        KernMailOptions options = new()
        {
            DefaultFrom = new KernMailAddress("noreply@example.com"),
        };
        IMailTransport transport = CreateTransport(options, new FakeTimeProvider(FixedNow));

        using CancellationTokenSource cts = new();
        await cts.CancelAsync();

        _ = await Assert.ThrowsAsync<OperationCanceledException>(() => transport.SendAsync(
            new KernMailMessage
            {
                To = [new KernMailAddress("alice@example.com")],
                Subject = "Cancelled",
                TextBody = "Body",
            },
            cts.Token));
    }

    [Fact]
    public async Task CheckHealthAsync_HealthyAndHonorsCancelledToken()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        KernMailOptions options = new()
        {
            DefaultFrom = new KernMailAddress("noreply@example.com"),
        };
        IMailTransport transport = CreateTransport(options, new FakeTimeProvider(FixedNow));

        await transport.CheckHealthAsync(ct);

        using CancellationTokenSource cts = new();
        await cts.CancelAsync();

        _ = await Assert.ThrowsAsync<OperationCanceledException>(() => transport.CheckHealthAsync(cts.Token));
    }
}

public sealed class InMemoryMailTransportContractTests : MailTransportContractTests
{
    protected override string ExpectedTransportName => "in-memory";

    protected override IMailTransport CreateTransport(KernMailOptions options, TimeProvider timeProvider)
        => new InMemoryMailTransport(options, timeProvider);

    [Fact]
    public async Task InMemoryTransport_StoresAndClearsSentMessages()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        KernMailOptions options = new() { DefaultFrom = new KernMailAddress("noreply@example.com") };
        InMemoryMailTransport transport = new(options, new FakeTimeProvider(FixedNow));

        _ = await transport.SendAsync(
            new KernMailMessage
            {
                To = [new KernMailAddress("alice@example.com")],
                Subject = "Hello",
                TextBody = "World",
            },
            ct);

        Assert.Single(transport.SentMessages);
        Assert.Equal("noreply@example.com", transport.SentMessages[0].From?.Address);

        transport.Clear();
        Assert.Empty(transport.SentMessages);
    }
}

public sealed class SmtpMailTransportContractTests : MailTransportContractTests
{
    private readonly List<FakeSmtpClient> _createdClients = [];

    protected override string ExpectedTransportName => "smtp";

    protected override IMailTransport CreateTransport(KernMailOptions options, TimeProvider timeProvider)
    {
        options.UseSmtp(smtp =>
        {
            smtp.Host = "smtp.example.test";
            smtp.Port = 587;
            smtp.Username = "mailer-user";
            smtp.Password = "mailer-secret";
            smtp.Security = KernSmtpSecurity.StartTls;
            smtp.ClientFactory = () =>
            {
                FakeSmtpClient fake = new();
                _createdClients.Add(fake);
                return fake;
            };
        });

        return new SmtpMailTransport(options, timeProvider);
    }

    [Fact]
    public async Task SmtpTransport_ConnectsAuthenticatesSendsMimeAndDisconnects()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        KernMailOptions options = new() { DefaultFrom = new KernMailAddress("noreply@example.com", "Kern") };
        IMailTransport transport = CreateTransport(options, new FakeTimeProvider(FixedNow));

        _ = await transport.SendAsync(
            new KernMailMessage
            {
                To = [new KernMailAddress("alice@example.com", "Alice")],
                Subject = "SMTP Test",
                HtmlBody = "<p>Hello</p>",
                TextBody = "Hello",
            },
            ct);

        FakeSmtpClient client = Assert.Single(_createdClients);
        Assert.Equal("smtp.example.test", client.ConnectedHost);
        Assert.Equal(587, client.ConnectedPort);
        Assert.Equal(SecureSocketOptions.StartTls, client.ConnectedSecurity);
        Assert.True(client.WasAuthenticated);
        Assert.True(client.WasDisconnected);
        MimeMessage sent = Assert.Single(client.SentMessages);
        Assert.Equal("SMTP Test", sent.Subject);
        Assert.Equal("noreply@example.com", sent.From.Mailboxes.Single().Address);
        Assert.Equal("alice@example.com", sent.To.Mailboxes.Single().Address);
    }

    [Fact]
    public async Task SmtpTransport_CheckHealthAsync_ConnectsAndDisconnectsWithoutSendingMail()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        KernMailOptions options = new() { DefaultFrom = new KernMailAddress("noreply@example.com", "Kern") };
        IMailTransport transport = CreateTransport(options, new FakeTimeProvider(FixedNow));

        await transport.CheckHealthAsync(ct);

        FakeSmtpClient client = Assert.Single(_createdClients);
        Assert.Equal("smtp.example.test", client.ConnectedHost);
        Assert.True(client.WasDisconnected);
        Assert.False(client.WasAuthenticated);
        Assert.Empty(client.SentMessages);
    }

    private sealed class FakeSmtpClient : SmtpClient
    {
        private bool _connected;

        public string? ConnectedHost { get; private set; }

        public int ConnectedPort { get; private set; }

        public SecureSocketOptions ConnectedSecurity { get; private set; }

        public bool WasAuthenticated { get; private set; }

        public bool WasDisconnected { get; private set; }

        public List<MimeMessage> SentMessages { get; } = [];

        public override bool IsConnected => _connected;

        public override Task ConnectAsync(string host, int port = 0, SecureSocketOptions options = SecureSocketOptions.Auto, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ConnectedHost = host;
            ConnectedPort = port;
            ConnectedSecurity = options;
            _connected = true;
            return Task.CompletedTask;
        }

        public override Task AuthenticateAsync(Encoding encoding, ICredentials credentials, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            WasAuthenticated = true;
            return Task.CompletedTask;
        }

        public override Task<SendResult> SendAsync(FormatOptions options, ISendRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SentMessages.Add(request.Message);
            return Task.FromResult(new SendResult("250 OK", [], []));
        }

        public override Task DisconnectAsync(bool quit, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _connected = false;
            WasDisconnected = true;
            return Task.CompletedTask;
        }
    }
}

public sealed class HttpApiMailTransportContractTests : MailTransportContractTests
{
    private const string _secretApiKey = "re_test_super_secret_key_999";

    protected override string ExpectedTransportName => "http-resend";

    protected override IMailTransport CreateTransport(KernMailOptions options, TimeProvider timeProvider)
    {
        options.UseResend(_secretApiKey, new Uri("https://mail-api.example.test/emails"));
        FakeHttpMessageHandler handler = new((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"id":"msg_12345"}""", Encoding.UTF8, "application/json"),
        }));

        return new HttpApiMailTransport(options, new FakeHttpClientFactory(handler), timeProvider);
    }

    [Fact]
    public async Task HttpApiTransport_PostmarkPayloadAndErrorRedactionWorkCorrectly()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string? capturedBody = null;
        string? capturedTokenHeader = null;

        FakeHttpMessageHandler postmarkHandler = new(async (request, token) =>
        {
            capturedTokenHeader = request.Headers.GetValues("X-Postmark-Server-Token").Single();
            capturedBody = await request.Content!.ReadAsStringAsync(token);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"MessageID":"pm-789"}""", Encoding.UTF8, "application/json"),
            };
        });

        KernMailOptions postmarkOptions = new() { DefaultFrom = new KernMailAddress("noreply@example.com") };
        postmarkOptions.UsePostmark(_secretApiKey, new Uri("https://postmark.example.test/email"));

        HttpApiMailTransport postmark = new(postmarkOptions, new FakeHttpClientFactory(postmarkHandler), new FakeTimeProvider(FixedNow));
        MailSendResult result = await postmark.SendAsync(
            new KernMailMessage
            {
                To = [new KernMailAddress("alice@example.com")],
                Subject = "Postmark Test",
                HtmlBody = "<p>Hi</p>",
                TextBody = "Hi",
            },
            ct);

        Assert.Equal("http-postmark", result.TransportName);
        Assert.Equal("pm-789", result.MessageId);
        Assert.Equal(_secretApiKey, capturedTokenHeader);
        Assert.NotNull(capturedBody);
        using JsonDocument doc = JsonDocument.Parse(capturedBody!);
        Assert.Equal("Postmark Test", doc.RootElement.GetProperty("Subject").GetString());

        // Error response must not echo API key or recipient PII from server body
        FakeHttpMessageHandler failingHandler = new((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
        {
            Content = new StringContent("""{"error":"Rejected alice@example.com with key re_test_super_secret_key_999"}""", Encoding.UTF8, "application/json"),
        }));

        HttpApiMailTransport failing = new(postmarkOptions, new FakeHttpClientFactory(failingHandler), new FakeTimeProvider(FixedNow));
        HttpRequestException ex = await Assert.ThrowsAsync<HttpRequestException>(() => failing.SendAsync(
            new KernMailMessage
            {
                To = [new KernMailAddress("alice@example.com")],
                Subject = "Fail",
                TextBody = "Body",
            },
            ct));

        Assert.Contains("422", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_secretApiKey, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("alice@example.com", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HttpApiTransport_CheckHealthAsync_UsesHeadWithoutApiKeyAndRedacts5xx()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        HttpMethod? capturedMethod = null;
        bool hadAuthHeader = false;

        KernMailOptions options = new() { DefaultFrom = new KernMailAddress("noreply@example.com") };
        options.UseResend(_secretApiKey, new Uri("https://mail.example.test/emails"));

        HttpApiMailTransport probe = new(
            options,
            new FakeHttpClientFactory(new FakeHttpMessageHandler((req, _) =>
            {
                capturedMethod = req.Method;
                hadAuthHeader = req.Headers.Contains("Authorization");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.MethodNotAllowed));
            })),
            new FakeTimeProvider(FixedNow));

        await probe.CheckHealthAsync(ct);
        Assert.Equal(HttpMethod.Head, capturedMethod);
        Assert.False(hadAuthHeader);

        HttpApiMailTransport failing = new(
            options,
            new FakeHttpClientFactory(new FakeHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent($"error {_secretApiKey} alice@example.com", Encoding.UTF8, "text/plain"),
            }))),
            new FakeTimeProvider(FixedNow));

        HttpRequestException ex = await Assert.ThrowsAsync<HttpRequestException>(() => failing.CheckHealthAsync(ct));
        Assert.Contains("503", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_secretApiKey, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("alice@example.com", ex.Message, StringComparison.Ordinal);
    }

    private sealed class FakeHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;

        public FakeHttpClientFactory(HttpMessageHandler handler)
        {
            _handler = handler;
        }

        public HttpClient CreateClient(string name)
        {
#pragma warning disable RS0030 // Test double factory returning an HttpClient backed by an in-memory handler.
            return new HttpClient(_handler, disposeHandler: false);
#pragma warning restore RS0030
        }
    }

    private sealed class FakeHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;

        public FakeHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return _responder(request, cancellationToken);
        }
    }
}
