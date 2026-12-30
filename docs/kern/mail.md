# Transactional Email (`Kern.Mail`)

`Kern.Mail` provides multi-node transactional email built directly on `Kern.Jobs`, ASP.NET Core's built-in Blazor SSR `HtmlRenderer`, `MailKit` (`5.2.1`), and `IHttpClientFactory`. Emails are validated synchronously on the caller and dispatched via `Kern.Jobs` (`SendMailJob`) by default so HTTP handlers never block on SMTP or third-party HTTP API calls and transient failures retry across worker nodes.

## Architecture

| Component | Role |
| --- | --- |
| `KernMailPackage` (`IKernPackage`) | Registers `IKernMailer`, `IKernMailTemplateRenderer`, `IMailTransport`, `SendMailJob` / `SendMailJobHandler` on `Kern.Jobs`, startup validation, and `mail:info` / `mail:test` CLI commands. |
| `IKernMailer` (`KernMailer`) | Application-facing email API: `SendAsync` / `SendTemplateAsync<TComponent>` (default queued dispatch via `Kern.Jobs`) and `SendNowAsync` / `SendTemplateNowAsync<TComponent>` (direct transport delivery). |
| `IKernMailTemplateRenderer` (`RazorMailTemplateRenderer`) | Renders standard `.razor` components via ASP.NET Core's built-in `HtmlRenderer` (Rules 5 & 8) and derives a plain-text fallback via `HtmlToPlainTextConverter` when `TextBody` is omitted. |
| `IMailTransport` | Pluggable delivery driver interface with `InMemoryMailTransport` (default fake for tests and zero-config local dev), `SmtpMailTransport` (MailKit `SmtpClient` + `MimeMessage`), and `HttpApiMailTransport` (`IHttpClientFactory`, supporting Generic, Resend, and Postmark). |
| `KernMailValidator` | Aggregates startup configuration errors before Kestrel binds (Rule 10) and enforces strict RFC 5322 address syntax, CRLF header-injection rejection, reserved-header protection, and size limits without echoing PII or secrets (Rules 14 & 20). |
| CLI Commands | `mail:info` and `mail:test --to <address> [--queue]` registered through `KernMailPackage`. |

## Wiring in `Bootstrap/AppOptions.cs`

Register `KernMailPackage` alongside `KernJobsPackage` in `Bootstrap/AppOptions.cs` (registration order between the two packages does not matter):

```csharp
using Kern.Jobs;
using Kern.Mail;

options.Packages.Add(new KernJobsPackage(jobs =>
{
    if (usePostgres)
    {
        jobs.PostgresConnectionString = databaseUrl;
    }
}));

options.Packages.Add(new KernMailPackage(mail =>
{
    mail.DefaultFrom = new KernMailAddress("noreply@example.com", "My App");

    // Leave transport unconfigured for InMemoryMailTransport (local dev & tests),
    // or configure exactly one production transport:
    //
    // mail.UseSmtp(smtp =>
    // {
    //     smtp.Host = "smtp.example.com";
    //     smtp.Port = 587;
    //     smtp.Username = Environment.GetEnvironmentVariable("SMTP_USER");
    //     smtp.Password = Environment.GetEnvironmentVariable("SMTP_PASSWORD");
    //     smtp.Security = KernSmtpSecurity.StartTls;
    // });
    //
    // mail.UseResend(Environment.GetEnvironmentVariable("RESEND_API_KEY")!);
    // mail.UsePostmark(Environment.GetEnvironmentVariable("POSTMARK_SERVER_TOKEN")!);
}));
```

Configuring more than one transport (`Smtp`, `HttpApi`, or `TransportFactory`) is rejected at startup with `KernStartupException` (Rule 11).

## Razor / Blazor SSR Templates

Write email templates as normal `.razor` components — no custom template engine or string interpolation:

```razor
<!DOCTYPE html>
<html lang="en">
<body>
    <h1>New Task Created</h1>
    <p>Task <strong>#@TaskId</strong>: @TaskTitle</p>
    @if (!string.IsNullOrWhiteSpace(Notes))
    {
        <p>@Notes</p>
    }
</body>
</html>

@code {
    [Parameter] public int TaskId { get; set; }
    [Parameter] public string TaskTitle { get; set; } = string.Empty;
    [Parameter] public string? Notes { get; set; }
}
```

Render and enqueue via `IKernMailer`:

```csharp
await mailer.SendTemplateAsync<TaskCreatedEmail>(
    new KernMailTemplateMessage
    {
        To = [new KernMailAddress("team@example.com", "Team")],
        Subject = $"New task created: {safeTitle}",
    },
    new Dictionary<string, object?>
    {
        ["TaskId"] = task.Id,
        ["TaskTitle"] = task.Title,
        ["Notes"] = task.Notes,
    },
    cancellationToken: cancellationToken);
```

When `KernMailTemplateMessage.TextBody` is omitted, `KernMailer` automatically derives a plain-text fallback from the rendered HTML so multipart `text/plain` + `text/html` clients always receive a readable message.

## Secret & PII Hygiene (Rule 14)

`Kern.Mail` treats email addresses, display names, subjects, bodies, reset links, custom header values, SMTP credentials, and HTTP API keys as sensitive:

- **Logs:** Structured logs record only `TransportName` and `RecipientCount` — never addresses, subjects, bodies, or credentials.
- **Traces & Metrics (`KernDiagnostics.MailSource` / `KernDiagnostics.MailMeter`):** `kern.mail.send` spans, `kern.mail.sent`, and `kern.mail.duration` emit only `kern.mail.transport`, `kern.mail.mode` (`"queued"` or `"direct"`), and `kern.mail.outcome` (`"ok"` or `"error"`).
- **Validation & HTTP Errors:** `KernMailValidator` and `HttpApiMailTransport` never echo rejected addresses, header values, bodies, server error payloads, or API keys in exception messages.
- **CLI Commands:** `mail:info` and `mail:test` redact sender/recipient addresses, SMTP credentials, and API keys.

## CLI Commands

```bash
# Inspect active transport, queue, limits, and redacted endpoint/SMTP host
dotnet run --project samples/Kern.Playground -- mail:info

# Send a direct test email to verify transport configuration
dotnet run --project samples/Kern.Playground -- mail:test --to you@example.com

# Enqueue a test email through Kern.Jobs
dotnet run --project samples/Kern.Playground -- mail:test --to you@example.com --queue
```

## Testing

All transports (`InMemoryMailTransport`, `SmtpMailTransport`, and `HttpApiMailTransport`) pass the shared `MailTransportContractTests` suite (Rule 19). In application tests, resolve `InMemoryMailTransport` from DI and inspect `SentMessages` after running `KernQueueWorker.ProcessOnceAsync(...)`.
