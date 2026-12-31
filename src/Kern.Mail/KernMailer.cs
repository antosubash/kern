using System.Diagnostics;
using Kern.Core.Diagnostics;
using Kern.Jobs;
using Kern.Mail.Rendering;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Kern.Mail;

/// <summary>
/// Application-facing transactional email service supporting default queued dispatch via <c>Kern.Jobs</c>,
/// direct transport delivery, and ASP.NET Core Razor/Blazor SSR component templates.
/// </summary>
public interface IKernMailer
{
    /// <summary>
    /// Validates and enqueues a transactional email for multi-node delivery via <c>Kern.Jobs</c>.
    /// </summary>
    Task<QueueEnqueueResult> SendAsync(
        KernMailMessage message,
        KernDispatchOptions? dispatchOptions = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Renders a Razor/Blazor SSR component to HTML (with automatic plain-text fallback when omitted)
    /// and enqueues the resulting email via <c>Kern.Jobs</c>.
    /// </summary>
    Task<QueueEnqueueResult> SendTemplateAsync<TComponent>(
        KernMailTemplateMessage message,
        IReadOnlyDictionary<string, object?>? parameters = null,
        KernDispatchOptions? dispatchOptions = null,
        CancellationToken cancellationToken = default)
        where TComponent : IComponent;

    /// <summary>
    /// Validates and sends a transactional email directly through the configured <see cref="IMailTransport"/>.
    /// </summary>
    Task<MailSendResult> SendNowAsync(
        KernMailMessage message,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Renders a Razor/Blazor SSR component to HTML (with automatic plain-text fallback when omitted)
    /// and sends the resulting email directly through the configured <see cref="IMailTransport"/>.
    /// </summary>
    Task<MailSendResult> SendTemplateNowAsync<TComponent>(
        KernMailTemplateMessage message,
        IReadOnlyDictionary<string, object?>? parameters = null,
        CancellationToken cancellationToken = default)
        where TComponent : IComponent;
}

public sealed partial class KernMailer : IKernMailer
{
    private readonly IMailTransport _transport;
    private readonly IKernMailTemplateRenderer _templateRenderer;
    private readonly KernMailOptions _options;
    private readonly IServiceProvider _services;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<KernMailer> _logger;

    public KernMailer(
        IMailTransport transport,
        IKernMailTemplateRenderer templateRenderer,
        KernMailOptions options,
        IServiceProvider services,
        ILogger<KernMailer> logger,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(templateRenderer);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(logger);

        _transport = transport;
        _templateRenderer = templateRenderer;
        _options = options;
        _services = services;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<QueueEnqueueResult> SendAsync(
        KernMailMessage message,
        KernDispatchOptions? dispatchOptions = null,
        CancellationToken cancellationToken = default)
    {
        KernMailMessage normalized = KernMailValidator.ValidateAndNormalizeMessage(message, _options);

        IKernQueue? queue = _services.GetService<IKernQueue>();
        if (queue is null)
        {
            throw new InvalidOperationException(
                "Queued email delivery requires Kern.Jobs. Install KernJobsPackage in KernOptions.Packages or call SendNowAsync for direct delivery.");
        }

        KernDispatchOptions effectiveDispatch = new()
        {
            Queue = string.IsNullOrWhiteSpace(dispatchOptions?.Queue) ? _options.QueueName : dispatchOptions.Queue,
            Delay = dispatchOptions?.Delay,
            DeduplicationKey = dispatchOptions?.DeduplicationKey,
        };

        return await queue.DispatchAsync(new SendMailJob(normalized), effectiveDispatch, cancellationToken);
    }

    public async Task<QueueEnqueueResult> SendTemplateAsync<TComponent>(
        KernMailTemplateMessage message,
        IReadOnlyDictionary<string, object?>? parameters = null,
        KernDispatchOptions? dispatchOptions = null,
        CancellationToken cancellationToken = default)
        where TComponent : IComponent
    {
        ArgumentNullException.ThrowIfNull(message);

        KernMailMessage rendered = await BuildTemplateMessageAsync<TComponent>(_templateRenderer, message, parameters, cancellationToken);
        return await SendAsync(rendered, dispatchOptions, cancellationToken);
    }

    public async Task<MailSendResult> SendNowAsync(
        KernMailMessage message,
        CancellationToken cancellationToken = default)
    {
        KernMailMessage normalized = KernMailValidator.ValidateAndNormalizeMessage(message, _options);
        int recipientCount = normalized.To.Count + normalized.Cc.Count + normalized.Bcc.Count;

        using Activity? activity = KernDiagnostics.MailSource.StartActivity("kern.mail.send", ActivityKind.Client);
        activity?.SetTag("kern.mail.transport", _transport.TransportName);
        activity?.SetTag("kern.mail.mode", "direct");

        long started = _timeProvider.GetTimestamp();
        try
        {
            MailSendResult result = await _transport.SendAsync(normalized, cancellationToken);
            double elapsedMs = _timeProvider.GetElapsedTime(started).TotalMilliseconds;

            TagList tags = new()
            {
                { "kern.mail.transport", _transport.TransportName },
                { "kern.mail.mode", "direct" },
                { "kern.mail.outcome", "ok" },
            };
            KernDiagnostics.MailSent.Add(1, tags);
            KernDiagnostics.MailDurationMs.Record(elapsedMs, tags);
            activity?.SetStatus(ActivityStatusCode.Ok);
            LogDirectMailDelivered(_logger, _transport.TransportName, recipientCount);
            return result;
        }
        catch (Exception)
        {
            double elapsedMs = _timeProvider.GetElapsedTime(started).TotalMilliseconds;

            TagList tags = new()
            {
                { "kern.mail.transport", _transport.TransportName },
                { "kern.mail.mode", "direct" },
                { "kern.mail.outcome", "error" },
            };
            KernDiagnostics.MailSent.Add(1, tags);
            KernDiagnostics.MailDurationMs.Record(elapsedMs, tags);
            activity?.SetStatus(ActivityStatusCode.Error);
            LogDirectMailFailed(_logger, _transport.TransportName, recipientCount);
            throw;
        }
    }

    public async Task<MailSendResult> SendTemplateNowAsync<TComponent>(
        KernMailTemplateMessage message,
        IReadOnlyDictionary<string, object?>? parameters = null,
        CancellationToken cancellationToken = default)
        where TComponent : IComponent
    {
        ArgumentNullException.ThrowIfNull(message);

        KernMailMessage rendered = await BuildTemplateMessageAsync<TComponent>(_templateRenderer, message, parameters, cancellationToken);
        return await SendNowAsync(rendered, cancellationToken);
    }

    internal static async Task<KernMailMessage> BuildTemplateMessageAsync<TComponent>(
        IKernMailTemplateRenderer templateRenderer,
        KernMailTemplateMessage template,
        IReadOnlyDictionary<string, object?>? parameters,
        CancellationToken cancellationToken)
        where TComponent : IComponent
    {
        string html = await templateRenderer.RenderAsync<TComponent>(parameters, cancellationToken);
        string? textBody = string.IsNullOrWhiteSpace(template.TextBody)
            ? HtmlToPlainTextConverter.Convert(html)
            : template.TextBody;

        return new KernMailMessage
        {
            From = template.From,
            To = template.To,
            Cc = template.Cc,
            Bcc = template.Bcc,
            ReplyTo = template.ReplyTo,
            Subject = template.Subject,
            HtmlBody = html,
            TextBody = string.IsNullOrWhiteSpace(textBody) ? null : textBody,
            Headers = template.Headers,
            Attachments = template.Attachments,
        };
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Delivered direct email via transport {TransportName} to {RecipientCount} recipient(s).")]
    private static partial void LogDirectMailDelivered(ILogger logger, string transportName, int recipientCount);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Direct email delivery failed via transport {TransportName} for {RecipientCount} recipient(s).")]
    private static partial void LogDirectMailFailed(ILogger logger, string transportName, int recipientCount);
}
