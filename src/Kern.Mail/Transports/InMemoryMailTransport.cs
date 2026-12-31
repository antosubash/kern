namespace Kern.Mail.Transports;

/// <summary>
/// Thread-safe in-memory <see cref="IMailTransport"/> fake for unit tests and zero-config local development.
/// </summary>
public sealed class InMemoryMailTransport : IMailTransport
{
    private readonly KernMailOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _gate = new();
    private readonly List<KernMailMessage> _sentMessages = [];
    private Exception? _healthCheckFailure;

    public InMemoryMailTransport(KernMailOptions? options = null, TimeProvider? timeProvider = null)
    {
        _options = options ?? new KernMailOptions();
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string TransportName => "in-memory";

    public IReadOnlyList<KernMailMessage> SentMessages
    {
        get
        {
            lock (_gate)
            {
                return [.. _sentMessages];
            }
        }
    }

    public Task<MailSendResult> SendAsync(KernMailMessage message, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        KernMailMessage normalized = KernMailValidator.ValidateAndNormalizeMessage(message, _options);

        string messageId = $"<{Guid.NewGuid():N}@kern.local>";
        DateTimeOffset sentAt = _timeProvider.GetUtcNow();

        lock (_gate)
        {
            _sentMessages.Add(normalized);
        }

        return Task.FromResult(new MailSendResult(messageId, TransportName, sentAt));
    }

    public Task CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        Exception? failure;
        lock (_gate)
        {
            failure = _healthCheckFailure;
        }

        return failure is not null ? Task.FromException(failure) : Task.CompletedTask;
    }

    public void SetHealthCheckFailure(Exception? exception)
    {
        lock (_gate)
        {
            _healthCheckFailure = exception;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _sentMessages.Clear();
        }
    }
}
