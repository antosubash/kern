namespace Kern.Mail;

/// <summary>
/// Represents an email mailbox address with an optional display name.
/// </summary>
public sealed record KernMailAddress(string Address, string? DisplayName = null);

/// <summary>
/// Represents a binary attachment included with a <see cref="KernMailMessage"/>.
/// Stored as base64 for immutable, JSON-friendly serialization across multi-node job queues.
/// </summary>
public sealed record KernMailAttachment(string FileName, string ContentType, string ContentBase64)
{
    public static KernMailAttachment FromBytes(string fileName, string contentType, ReadOnlySpan<byte> content)
        => new(fileName, contentType, Convert.ToBase64String(content));

    public byte[] GetContentBytes()
        => Convert.FromBase64String(ContentBase64);
}

/// <summary>
/// Represents a transactional email message ready for queued or direct delivery.
/// </summary>
public sealed class KernMailMessage
{
    public KernMailAddress? From { get; init; }

    public IReadOnlyList<KernMailAddress> To { get; init; } = [];

    public IReadOnlyList<KernMailAddress> Cc { get; init; } = [];

    public IReadOnlyList<KernMailAddress> Bcc { get; init; } = [];

    public KernMailAddress? ReplyTo { get; init; }

    public string Subject { get; init; } = string.Empty;

    public string? HtmlBody { get; init; }

    public string? TextBody { get; init; }

    public IReadOnlyDictionary<string, string>? Headers { get; init; }

    public IReadOnlyList<KernMailAttachment>? Attachments { get; init; }
}

/// <summary>
/// Envelope metadata for sending a Razor/Blazor SSR component email template.
/// </summary>
public sealed class KernMailTemplateMessage
{
    public KernMailAddress? From { get; init; }

    public IReadOnlyList<KernMailAddress> To { get; init; } = [];

    public IReadOnlyList<KernMailAddress> Cc { get; init; } = [];

    public IReadOnlyList<KernMailAddress> Bcc { get; init; } = [];

    public KernMailAddress? ReplyTo { get; init; }

    public string Subject { get; init; } = string.Empty;

    /// <summary>
    /// Optional explicit plain-text body. When null or whitespace, a plain-text fallback
    /// is derived automatically from the rendered Razor HTML output.
    /// </summary>
    public string? TextBody { get; init; }

    public IReadOnlyDictionary<string, string>? Headers { get; init; }

    public IReadOnlyList<KernMailAttachment>? Attachments { get; init; }
}

/// <summary>
/// Result returned by an <see cref="IMailTransport"/> after delivering a message.
/// </summary>
public sealed record MailSendResult(string? MessageId, string TransportName, DateTimeOffset SentAtUtc);
