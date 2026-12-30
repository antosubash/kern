using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kern.Jobs;
using Kern.Mail;
using Kern.Mail.Rendering;
using Kern.Mail.Transports;
using Microsoft.AspNetCore.Components;

namespace Kern.Testing;

/// <summary>
/// Recorded transactional email captured by <see cref="KernTestApp{TEntryPoint}"/> when fake mail is enabled.
/// </summary>
public sealed record SentMailRecord(
    KernMailMessage Message,
    Type? TemplateType,
    bool Queued,
    DateTimeOffset RecordedAtUtc);

/// <summary>
/// Scoped assertions over emails captured by a <see cref="KernTestApp{TEntryPoint}"/> instance.
/// </summary>
public sealed class KernMailAssertions
{
    private readonly FakeMailState _state;

    internal KernMailAssertions(FakeMailState state)
    {
        _state = state;
    }

    public IReadOnlyList<SentMailRecord> Messages => _state.GetMessages();

    public IReadOnlyList<KernMailMessage> DeliveredMessages => _state.GetDeliveredMessages();

    public SentMailRecord AssertSent<TTemplate>(Func<SentMailRecord, bool>? predicate = null)
        where TTemplate : IComponent
    {
        IReadOnlyList<SentMailRecord> snapshot = _state.GetMessages();
        SentMailRecord? match = snapshot.FirstOrDefault(record =>
            record.TemplateType == typeof(TTemplate) && (predicate is null || predicate(record)));

        if (match is null)
        {
            throw new KernAssertionException(
                $"Expected an email rendered with template '{typeof(TTemplate).Name}' to be sent, but no matching message was found ({snapshot.Count} recorded).");
        }

        return match;
    }

    public SentMailRecord AssertSentTo(string email)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        string target = email.Trim();

        IReadOnlyList<SentMailRecord> snapshot = _state.GetMessages();
        SentMailRecord? match = snapshot.FirstOrDefault(record => HasRecipient(record.Message, target));

        if (match is null)
        {
            throw new KernAssertionException(
                $"Expected an email to be sent to the specified recipient, but no matching message was found ({snapshot.Count} recorded).");
        }

        return match;
    }

    public void AssertNothingSent()
    {
        IReadOnlyList<SentMailRecord> snapshot = _state.GetMessages();
        if (snapshot.Count > 0)
        {
            throw new KernAssertionException(
                $"Expected no emails to be sent, but {snapshot.Count} message(s) were recorded.");
        }
    }

    public void Clear() => _state.Clear();

    private static bool HasRecipient(KernMailMessage message, string target) =>
        message.To.Any(address => string.Equals(address.Address, target, StringComparison.OrdinalIgnoreCase))
        || message.Cc.Any(address => string.Equals(address.Address, target, StringComparison.OrdinalIgnoreCase))
        || message.Bcc.Any(address => string.Equals(address.Address, target, StringComparison.OrdinalIgnoreCase));
}

internal sealed class FakeMailState
{
    private readonly Lock _gate = new();
    private readonly List<SentMailRecord> _messages = [];
    private readonly Dictionary<string, int> _pendingQueuedFingerprints = new(StringComparer.Ordinal);
    private readonly AsyncLocal<int> _suppressTransportDepth = new();
    private InMemoryMailTransport? _transport;

    public bool IsTransportRecordingSuppressed => _suppressTransportDepth.Value > 0;

    public IDisposable SuppressTransportRecording()
    {
        _suppressTransportDepth.Value++;
        return new SuppressionScope(this);
    }

    public void AttachTransport(InMemoryMailTransport transport)
    {
        lock (_gate)
        {
            _transport = transport;
        }
    }

    public IReadOnlyList<SentMailRecord> GetMessages()
    {
        lock (_gate)
        {
            return [.. _messages];
        }
    }

    public IReadOnlyList<KernMailMessage> GetDeliveredMessages()
    {
        InMemoryMailTransport? transport;
        lock (_gate)
        {
            transport = _transport;
        }

        return transport is null ? [] : transport.SentMessages;
    }

    public void Record(KernMailMessage message, Type? templateType, bool queued, DateTimeOffset recordedAtUtc)
    {
        lock (_gate)
        {
            _messages.Add(new SentMailRecord(message, templateType, queued, recordedAtUtc));
            if (queued)
            {
                string fingerprint = ComputeFingerprint(message);
                _pendingQueuedFingerprints[fingerprint] = _pendingQueuedFingerprints.GetValueOrDefault(fingerprint) + 1;
            }
        }
    }

    public void RecordDirectTransportDeliveryIfUnseen(KernMailMessage message, DateTimeOffset recordedAtUtc)
    {
        string fingerprint = ComputeFingerprint(message);
        lock (_gate)
        {
            if (_pendingQueuedFingerprints.TryGetValue(fingerprint, out int remaining) && remaining > 0)
            {
                if (remaining == 1)
                {
                    _pendingQueuedFingerprints.Remove(fingerprint);
                }
                else
                {
                    _pendingQueuedFingerprints[fingerprint] = remaining - 1;
                }

                return;
            }

            _messages.Add(new SentMailRecord(message, TemplateType: null, Queued: true, recordedAtUtc));
        }
    }

    public void Clear()
    {
        InMemoryMailTransport? transport;
        lock (_gate)
        {
            _messages.Clear();
            _pendingQueuedFingerprints.Clear();
            transport = _transport;
        }

        transport?.Clear();
    }

    private sealed class SuppressionScope(FakeMailState owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner._suppressTransportDepth.Value = Math.Max(0, owner._suppressTransportDepth.Value - 1);
            }
        }
    }

    private static string ComputeFingerprint(KernMailMessage message)
    {
        string raw = JsonSerializer.Serialize(new
        {
            To = message.To.Select(static a => a.Address).Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            Cc = message.Cc.Select(static a => a.Address).Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            Bcc = message.Bcc.Select(static a => a.Address).Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            message.Subject,
            message.HtmlBody,
            message.TextBody,
        });

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexStringLower(hash);
    }
}

internal sealed class ScopedMailCapture
{
    public Type? LastTemplateType { get; set; }

    public string? LastHtmlBody { get; set; }

    public void ResetTemplate()
    {
        LastTemplateType = null;
        LastHtmlBody = null;
    }
}

internal sealed class RecordingMailTemplateRenderer(
    IKernMailTemplateRenderer inner,
    ScopedMailCapture capture) : IKernMailTemplateRenderer
{
    public async Task<string> RenderAsync<TComponent>(
        IReadOnlyDictionary<string, object?>? parameters = null,
        CancellationToken cancellationToken = default)
        where TComponent : IComponent
    {
        string html = await inner.RenderAsync<TComponent>(parameters, cancellationToken);
        capture.LastTemplateType = typeof(TComponent);
        capture.LastHtmlBody = html;
        return html;
    }
}

internal sealed class RecordingKernMailer(
    IKernMailer inner,
    KernMailOptions options,
    FakeMailState state,
    ScopedMailCapture capture,
    TimeProvider timeProvider) : IKernMailer
{
    public async Task<QueueEnqueueResult> SendAsync(
        KernMailMessage message,
        KernDispatchOptions? dispatchOptions = null,
        CancellationToken cancellationToken = default)
    {
        QueueEnqueueResult result = await inner.SendAsync(message, dispatchOptions, cancellationToken);
        KernMailMessage normalized = KernMailValidator.ValidateAndNormalizeMessage(message, options);
        state.Record(normalized, templateType: null, queued: true, timeProvider.GetUtcNow());
        return result;
    }

    public async Task<QueueEnqueueResult> SendTemplateAsync<TComponent>(
        KernMailTemplateMessage message,
        IReadOnlyDictionary<string, object?>? parameters = null,
        KernDispatchOptions? dispatchOptions = null,
        CancellationToken cancellationToken = default)
        where TComponent : IComponent
    {
        capture.ResetTemplate();
        QueueEnqueueResult result = await inner.SendTemplateAsync<TComponent>(message, parameters, dispatchOptions, cancellationToken);
        KernMailMessage normalized = BuildNormalizedTemplateMessage(message, capture.LastHtmlBody);
        state.Record(normalized, typeof(TComponent), queued: true, timeProvider.GetUtcNow());
        return result;
    }

    public async Task<MailSendResult> SendNowAsync(
        KernMailMessage message,
        CancellationToken cancellationToken = default)
    {
        using IDisposable _ = state.SuppressTransportRecording();
        MailSendResult result = await inner.SendNowAsync(message, cancellationToken);
        KernMailMessage normalized = KernMailValidator.ValidateAndNormalizeMessage(message, options);
        state.Record(normalized, templateType: null, queued: false, timeProvider.GetUtcNow());
        return result;
    }

    public async Task<MailSendResult> SendTemplateNowAsync<TComponent>(
        KernMailTemplateMessage message,
        IReadOnlyDictionary<string, object?>? parameters = null,
        CancellationToken cancellationToken = default)
        where TComponent : IComponent
    {
        capture.ResetTemplate();
        using IDisposable _ = state.SuppressTransportRecording();
        MailSendResult result = await inner.SendTemplateNowAsync<TComponent>(message, parameters, cancellationToken);
        KernMailMessage normalized = BuildNormalizedTemplateMessage(message, capture.LastHtmlBody);
        state.Record(normalized, typeof(TComponent), queued: false, timeProvider.GetUtcNow());
        return result;
    }

    private KernMailMessage BuildNormalizedTemplateMessage(KernMailTemplateMessage template, string? html)
    {
        string? textBody = string.IsNullOrWhiteSpace(template.TextBody)
            ? HtmlToPlainTextConverter.Convert(html ?? string.Empty)
            : template.TextBody;

        KernMailMessage built = new()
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

        return KernMailValidator.ValidateAndNormalizeMessage(built, options);
    }
}

internal sealed class RecordingMailTransport(
    InMemoryMailTransport inner,
    FakeMailState state,
    TimeProvider timeProvider) : IMailTransport
{
    public string TransportName => inner.TransportName;

    public async Task<MailSendResult> SendAsync(KernMailMessage message, CancellationToken cancellationToken = default)
    {
        MailSendResult result = await inner.SendAsync(message, cancellationToken);
        if (!state.IsTransportRecordingSuppressed)
        {
            state.RecordDirectTransportDeliveryIfUnseen(message, timeProvider.GetUtcNow());
        }

        return result;
    }
}
