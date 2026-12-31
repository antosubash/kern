using System.Globalization;

namespace Kern.Core.Notifications.Sms;

/// <summary>
/// Thread-safe per-instance in-memory <see cref="ISmsTransport"/> for unit tests and zero-config local development.
/// </summary>
public sealed class InMemorySmsTransport : ISmsTransport
{
    private readonly KernSmsOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _gate = new();
    private readonly List<SmsMessage> _sentMessages = [];

    public InMemorySmsTransport(KernSmsOptions? options = null, TimeProvider? timeProvider = null)
    {
        _options = options ?? new KernSmsOptions();
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string Name => KernSmsOptions.InMemoryDriver;

    public IReadOnlyList<SmsMessage> SentMessages
    {
        get
        {
            lock (_gate)
            {
                return [.. _sentMessages];
            }
        }
    }

    public Task<SmsSendResult> SendAsync(SmsMessage message, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        SmsMessage normalized = KernSmsValidator.ValidateAndNormalizeMessage(message, _options);

        long timestampMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        string messageId = string.Create(
            CultureInfo.InvariantCulture,
            $"sms-inmem-{timestampMs}-{Guid.NewGuid():N}");

        lock (_gate)
        {
            _sentMessages.Add(normalized);
        }

        return Task.FromResult(new SmsSendResult(messageId, Name));
    }

    public void Clear()
    {
        lock (_gate)
        {
            _sentMessages.Clear();
        }
    }
}
