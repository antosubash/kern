using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Kern.Core;
using MimeKit;

namespace Kern.Mail;

public static partial class KernMailValidator
{
    private const int _maxEmailAddressLength = 254;
    private const int _maxDisplayNameLength = 256;
    private const int _maxHeaderNameLength = 128;
    private const int _maxHeaderValueLength = 998;
    private const int _maxFileNameLength = 255;

    private static readonly HashSet<string> _reservedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "From",
        "To",
        "Cc",
        "Bcc",
        "Reply-To",
        "Subject",
        "Date",
        "Message-Id",
        "MIME-Version",
        "Content-Type",
        "Content-Transfer-Encoding",
        "Sender",
        "Return-Path",
    };

    [GeneratedRegex(@"\A[a-z][a-z0-9._-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex QueueNamePattern();

    [GeneratedRegex(@"\A[A-Za-z0-9!#$%&'*+\-.^_`|~]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex HeaderNamePattern();

    [GeneratedRegex(@"\A[A-Za-z0-9!#$%&'*+\-.^_`|~]+/[A-Za-z0-9!#$%&'*+\-.^_`|~]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex MediaTypePattern();

    public static IReadOnlyList<string> CollectErrors(KernMailOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string> errors = [];

        if (options.DefaultFrom is not null)
        {
            ValidateAddressForStartup(options.DefaultFrom, "DefaultFrom", errors);
        }

        if (string.IsNullOrWhiteSpace(options.QueueName) || !QueueNamePattern().IsMatch(options.QueueName))
        {
            errors.Add("QueueName must start with a lowercase ASCII letter and contain only lowercase letters, digits, '.', '_', or '-'.");
        }

        if (options.MaxAttempts < 1)
        {
            errors.Add("MaxAttempts must be at least 1.");
        }

        if (options.Backoff is null || options.Backoff.Any(static delay => delay < TimeSpan.Zero))
        {
            errors.Add("Backoff must not be null and every retry delay must be non-negative.");
        }

        if (options.JobTimeout is { } jobTimeout && jobTimeout <= TimeSpan.Zero)
        {
            errors.Add("JobTimeout must be greater than zero when specified.");
        }

        if (options.MaxRecipientsPerMessage is < 1 or > 500)
        {
            errors.Add("MaxRecipientsPerMessage must be between 1 and 500.");
        }

        if (options.MaxSubjectLength is < 1 or > 998)
        {
            errors.Add("MaxSubjectLength must be between 1 and 998.");
        }

        if (options.MaxBodyBytes is < 1024 or > 25 * 1024 * 1024)
        {
            errors.Add("MaxBodyBytes must be between 1024 and 26214400 bytes.");
        }

        if (options.MaxAttachments is < 0 or > 50)
        {
            errors.Add("MaxAttachments must be between 0 and 50.");
        }

        if (options.MaxAttachmentBytes is < 1024 or > 25 * 1024 * 1024)
        {
            errors.Add("MaxAttachmentBytes must be between 1024 and 26214400 bytes.");
        }

        int transportCount = (options.Smtp is not null ? 1 : 0)
            + (options.HttpApi is not null ? 1 : 0)
            + (options.TransportFactory is not null ? 1 : 0);

        if (transportCount > 1)
        {
            errors.Add("Configure at most one mail transport (Smtp, HttpApi, or TransportFactory).");
        }

        if (options.Smtp is not null)
        {
            ValidateSmtpOptions(options.Smtp, errors);
        }

        if (options.HttpApi is not null)
        {
            ValidateHttpOptions(options.HttpApi, errors);
        }

        return errors;
    }

    public static void Validate(KernMailOptions options)
    {
        IReadOnlyList<string> errors = CollectErrors(options);
        if (errors.Count > 0)
        {
            throw new KernStartupException(errors);
        }
    }

    /// <summary>
    /// Validates a message and returns a normalized copy with <see cref="KernMailOptions.DefaultFrom"/> applied.
    /// Validation errors never echo email addresses, subjects, bodies, header values, or secrets (Rule 14).
    /// </summary>
    public static KernMailMessage ValidateAndNormalizeMessage(KernMailMessage message, KernMailOptions options)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(options);

        KernMailAddress? from = message.From ?? options.DefaultFrom;
        if (from is null)
        {
            throw new ArgumentException(
                "A sender address is required. Set KernMailMessage.From or configure KernMailOptions.DefaultFrom.",
                nameof(message));
        }

        ValidateAddress(from, "From");

        if (message.To is null || message.To.Count == 0)
        {
            throw new ArgumentException("At least one 'To' recipient is required.", nameof(message));
        }

        IReadOnlyList<KernMailAddress> cc = message.Cc ?? [];
        IReadOnlyList<KernMailAddress> bcc = message.Bcc ?? [];

        int totalRecipients = message.To.Count + cc.Count + bcc.Count;
        if (totalRecipients > options.MaxRecipientsPerMessage)
        {
            throw new ArgumentException(
                $"Total recipient count exceeds the configured maximum of {options.MaxRecipientsPerMessage}.",
                nameof(message));
        }

        foreach (KernMailAddress recipient in message.To)
        {
            ValidateAddress(recipient, "To");
        }

        foreach (KernMailAddress recipient in cc)
        {
            ValidateAddress(recipient, "Cc");
        }

        foreach (KernMailAddress recipient in bcc)
        {
            ValidateAddress(recipient, "Bcc");
        }

        if (message.ReplyTo is not null)
        {
            ValidateAddress(message.ReplyTo, "ReplyTo");
        }

        ValidateSubject(message.Subject, options.MaxSubjectLength);
        ValidateBodies(message.HtmlBody, message.TextBody, options.MaxBodyBytes);
        ValidateHeaders(message.Headers);
        ValidateAttachments(message.Attachments, options.MaxAttachments, options.MaxAttachmentBytes);

        return new KernMailMessage
        {
            From = new KernMailAddress(from.Address.Trim(), from.DisplayName?.Trim()),
            To = NormalizeAddresses(message.To),
            Cc = NormalizeAddresses(cc),
            Bcc = NormalizeAddresses(bcc),
            ReplyTo = message.ReplyTo is null
                ? null
                : new KernMailAddress(message.ReplyTo.Address.Trim(), message.ReplyTo.DisplayName?.Trim()),
            Subject = message.Subject.Trim(),
            HtmlBody = string.IsNullOrWhiteSpace(message.HtmlBody) ? null : message.HtmlBody,
            TextBody = string.IsNullOrWhiteSpace(message.TextBody) ? null : message.TextBody,
            Headers = message.Headers is null ? null : new Dictionary<string, string>(message.Headers, StringComparer.OrdinalIgnoreCase),
            Attachments = message.Attachments is null ? null : [.. message.Attachments],
        };
    }

    public static bool IsValidAddress(string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            return false;
        }

        if (ContainsHeaderInjectionOrControlChars(address))
        {
            return false;
        }

        string trimmed = address.Trim();
        if (trimmed.Length > _maxEmailAddressLength)
        {
            return false;
        }

        // Reject angle brackets, commas, semicolons, or whitespace inside the bare address.
        foreach (char ch in trimmed)
        {
            if (char.IsWhiteSpace(ch) || ch is '<' or '>' or ',' or ';')
            {
                return false;
            }
        }

        int atIndex = trimmed.IndexOf('@', StringComparison.Ordinal);
        if (atIndex <= 0 || atIndex != trimmed.LastIndexOf('@', StringComparison.Ordinal) || atIndex == trimmed.Length - 1)
        {
            return false;
        }

        string domain = trimmed[(atIndex + 1)..];
        if (domain[0] == '.'
            || domain[^1] == '.'
            || domain.Contains("..", StringComparison.Ordinal)
            || !domain.Contains('.', StringComparison.Ordinal))
        {
            return false;
        }

        return MailboxAddress.TryParse(ParserOptions.Default, trimmed, out MailboxAddress? parsed)
            && string.Equals(parsed.Address, trimmed, StringComparison.Ordinal);
    }

    internal static string FormatRedactedEndpoint(Uri? endpoint)
    {
        if (endpoint is null)
        {
            return "(not set)";
        }

        if (!endpoint.IsAbsoluteUri)
        {
            return "(invalid)";
        }

        string portPart = endpoint.IsDefaultPort
            ? string.Empty
            : $":{endpoint.Port.ToString(CultureInfo.InvariantCulture)}";

        return $"{endpoint.GetLeftPart(UriPartial.Scheme)}{endpoint.Host}{portPart}";
    }

    private static void ValidateSmtpOptions(KernSmtpOptions smtp, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(smtp.Host) || ContainsHeaderInjectionOrControlChars(smtp.Host))
        {
            errors.Add("Smtp.Host must be a non-empty hostname without control characters.");
        }

        if (smtp.Port is < 1 or > 65535)
        {
            errors.Add("Smtp.Port must be between 1 and 65535.");
        }

        if (!Enum.IsDefined(smtp.Security))
        {
            errors.Add("Smtp.Security must be a valid KernSmtpSecurity value.");
        }

        if (smtp.Timeout <= TimeSpan.Zero)
        {
            errors.Add("Smtp.Timeout must be greater than zero.");
        }

        bool hasUser = !string.IsNullOrWhiteSpace(smtp.Username);
        bool hasPass = !string.IsNullOrEmpty(smtp.Password);
        if (hasUser != hasPass)
        {
            errors.Add("Smtp.Username and Smtp.Password must either both be provided or both be omitted.");
        }
    }

    private static void ValidateHttpOptions(KernHttpMailOptions http, List<string> errors)
    {
        if (!Enum.IsDefined(http.Provider))
        {
            errors.Add("HttpApi.Provider must be a valid KernHttpMailProvider value.");
        }

        if (http.Endpoint is null || !http.Endpoint.IsAbsoluteUri ||
            (!string.Equals(http.Endpoint.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(http.Endpoint.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)))
        {
            errors.Add("HttpApi.Endpoint must be an absolute HTTP or HTTPS URI.");
        }
        else if (!string.IsNullOrEmpty(http.Endpoint.UserInfo))
        {
            errors.Add("HttpApi.Endpoint must not contain embedded credentials (userinfo). Use HttpApi.ApiKey instead.");
        }

        if (string.IsNullOrWhiteSpace(http.ApiKey) || ContainsHeaderInjectionOrControlChars(http.ApiKey))
        {
            errors.Add("HttpApi.ApiKey must be a non-empty string without control characters.");
        }

        if (string.IsNullOrWhiteSpace(http.AuthHeaderName) || !HeaderNamePattern().IsMatch(http.AuthHeaderName))
        {
            errors.Add("HttpApi.AuthHeaderName must be a valid HTTP header name.");
        }

        if (http.AuthHeaderPrefix is not null && ContainsHeaderInjectionOrControlChars(http.AuthHeaderPrefix))
        {
            errors.Add("HttpApi.AuthHeaderPrefix must not contain control characters.");
        }

        if (http.Timeout <= TimeSpan.Zero)
        {
            errors.Add("HttpApi.Timeout must be greater than zero.");
        }

        if (string.IsNullOrWhiteSpace(http.HttpClientName))
        {
            errors.Add("HttpApi.HttpClientName must not be blank.");
        }
    }

    private static void ValidateAddressForStartup(KernMailAddress address, string fieldName, List<string> errors)
    {
        if (!IsValidAddress(address.Address))
        {
            errors.Add($"{fieldName}.Address must be a valid email address without control characters.");
        }

        if (address.DisplayName is not null)
        {
            if (ContainsHeaderInjectionOrControlChars(address.DisplayName))
            {
                errors.Add($"{fieldName}.DisplayName must not contain CR, LF, or control characters.");
            }
            else if (address.DisplayName.Length > _maxDisplayNameLength)
            {
                errors.Add($"{fieldName}.DisplayName exceeds the maximum length of {_maxDisplayNameLength} characters.");
            }
        }
    }

    private static void ValidateAddress(KernMailAddress? address, string fieldName)
    {
        if (address is null)
        {
            throw new ArgumentException($"{fieldName} address entry must not be null.", fieldName);
        }

        if (!IsValidAddress(address.Address))
        {
            throw new ArgumentException(
                $"{fieldName} contains a malformed email address or disallowed control characters.",
                fieldName);
        }

        if (address.DisplayName is not null)
        {
            if (ContainsHeaderInjectionOrControlChars(address.DisplayName))
            {
                throw new ArgumentException(
                    $"{fieldName} display name must not contain CR, LF, or control characters.",
                    fieldName);
            }

            if (address.DisplayName.Length > _maxDisplayNameLength)
            {
                throw new ArgumentException(
                    $"{fieldName} display name exceeds the maximum length of {_maxDisplayNameLength} characters.",
                    fieldName);
            }
        }
    }

    private static void ValidateSubject(string? subject, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(subject))
        {
            throw new ArgumentException("Email subject must not be blank.", nameof(subject));
        }

        if (ContainsHeaderInjectionOrControlChars(subject))
        {
            throw new ArgumentException("Email subject must not contain CR, LF, or control characters.", nameof(subject));
        }

        if (subject.Length > maxLength)
        {
            throw new ArgumentException(
                $"Email subject exceeds the configured maximum length of {maxLength} characters.",
                nameof(subject));
        }
    }

    private static void ValidateBodies(string? htmlBody, string? textBody, int maxBodyBytes)
    {
        bool hasHtml = !string.IsNullOrWhiteSpace(htmlBody);
        bool hasText = !string.IsNullOrWhiteSpace(textBody);

        if (!hasHtml && !hasText)
        {
            throw new ArgumentException("At least one of HtmlBody or TextBody must be non-empty.");
        }

        if (hasHtml && Encoding.UTF8.GetByteCount(htmlBody!) > maxBodyBytes)
        {
            throw new ArgumentException($"HtmlBody exceeds the configured maximum size of {maxBodyBytes} bytes.");
        }

        if (hasText && Encoding.UTF8.GetByteCount(textBody!) > maxBodyBytes)
        {
            throw new ArgumentException($"TextBody exceeds the configured maximum size of {maxBodyBytes} bytes.");
        }
    }

    private static void ValidateHeaders(IReadOnlyDictionary<string, string>? headers)
    {
        if (headers is null)
        {
            return;
        }

        foreach (KeyValuePair<string, string> header in headers)
        {
            if (string.IsNullOrWhiteSpace(header.Key)
                || header.Key.Length > _maxHeaderNameLength
                || !HeaderNamePattern().IsMatch(header.Key))
            {
                throw new ArgumentException("Custom mail header name is invalid or contains disallowed characters.");
            }

            if (_reservedHeaders.Contains(header.Key))
            {
                throw new ArgumentException("Custom mail headers must not override reserved envelope or MIME headers.");
            }

            if (header.Value is null
                || header.Value.Length > _maxHeaderValueLength
                || ContainsHeaderInjectionOrControlChars(header.Value))
            {
                throw new ArgumentException("Custom mail header value must not be null, oversized, or contain CR, LF, or control characters.");
            }
        }
    }

    private static void ValidateAttachments(
        IReadOnlyList<KernMailAttachment>? attachments,
        int maxAttachments,
        int maxAttachmentBytes)
    {
        if (attachments is null || attachments.Count == 0)
        {
            return;
        }

        if (attachments.Count > maxAttachments)
        {
            throw new ArgumentException($"Attachment count exceeds the configured maximum of {maxAttachments}.");
        }

        foreach (KernMailAttachment attachment in attachments)
        {
            if (attachment is null)
            {
                throw new ArgumentException("Attachment entry must not be null.");
            }

            if (string.IsNullOrWhiteSpace(attachment.FileName)
                || attachment.FileName.Length > _maxFileNameLength
                || ContainsHeaderInjectionOrControlChars(attachment.FileName)
                || attachment.FileName.Contains('/', StringComparison.Ordinal)
                || attachment.FileName.Contains('\\', StringComparison.Ordinal))
            {
                throw new ArgumentException("Attachment filename is invalid or contains disallowed characters.");
            }

            if (string.IsNullOrWhiteSpace(attachment.ContentType) || !MediaTypePattern().IsMatch(attachment.ContentType))
            {
                throw new ArgumentException("Attachment content type must be a valid MIME type (e.g. application/pdf).");
            }

            if (attachment.ContentBase64 is null)
            {
                throw new ArgumentException("Attachment content must not be null.");
            }

            long estimatedBytes = (attachment.ContentBase64.Length * 3L) / 4L;
            if (estimatedBytes > maxAttachmentBytes + 3)
            {
                throw new ArgumentException($"Attachment content exceeds the configured maximum of {maxAttachmentBytes} bytes.");
            }

            byte[] decoded;
            try
            {
                decoded = Convert.FromBase64String(attachment.ContentBase64);
            }
            catch (FormatException)
            {
                throw new ArgumentException("Attachment content must be valid base64.");
            }

            if (decoded.Length > maxAttachmentBytes)
            {
                throw new ArgumentException($"Attachment content exceeds the configured maximum of {maxAttachmentBytes} bytes.");
            }
        }
    }

    private static bool ContainsHeaderInjectionOrControlChars(string value)
    {
        foreach (char ch in value)
        {
            if (ch is '\r' or '\n' or '\0' || char.IsControl(ch))
            {
                return true;
            }
        }

        return false;
    }

    private static KernMailAddress[] NormalizeAddresses(IReadOnlyList<KernMailAddress> addresses)
    {
        if (addresses.Count == 0)
        {
            return [];
        }

        KernMailAddress[] normalized = new KernMailAddress[addresses.Count];
        for (int i = 0; i < addresses.Count; i++)
        {
            normalized[i] = new KernMailAddress(addresses[i].Address.Trim(), addresses[i].DisplayName?.Trim());
        }

        return normalized;
    }
}
