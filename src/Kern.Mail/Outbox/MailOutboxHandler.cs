using System.Text.Json;
using System.Text.Json.Serialization;
using Kern.Data.Outbox;
using Kern.Jobs;

namespace Kern.Mail.Outbox;

public sealed record MailOutboxPayload(
    KernMailMessage Message,
    string? Queue = null,
    TimeSpan? Delay = null,
    string? DeduplicationKey = null);

public sealed class MailOutboxHandler : IOutboxHandler
{
    public const string OutboxKind = "mail";

    internal static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private readonly IKernMailer _mailer;
    private readonly KernMailOptions _options;

    public MailOutboxHandler(IKernMailer mailer, KernMailOptions options)
    {
        ArgumentNullException.ThrowIfNull(mailer);
        ArgumentNullException.ThrowIfNull(options);

        _mailer = mailer;
        _options = options;
    }

    public string Kind => OutboxKind;

    public async Task DispatchAsync(OutboxMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);

        MailOutboxPayload payload = JsonSerializer.Deserialize<MailOutboxPayload>(message.PayloadJson, SerializerOptions)
            ?? throw new JsonException("Mail outbox payload deserialized to null.");

        KernMailMessage normalized = KernMailValidator.ValidateAndNormalizeMessage(payload.Message, _options);
        KernDispatchOptions dispatchOptions = new()
        {
            Queue = string.IsNullOrWhiteSpace(payload.Queue) ? _options.QueueName : payload.Queue,
            Delay = payload.Delay,
            DeduplicationKey = string.IsNullOrWhiteSpace(payload.DeduplicationKey)
                ? $"outbox:{message.Id}"
                : payload.DeduplicationKey,
        };

        _ = await _mailer.SendAsync(normalized, dispatchOptions, cancellationToken);
    }
}
