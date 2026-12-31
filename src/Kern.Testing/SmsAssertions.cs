using System.Globalization;
using Kern.Core.Notifications.Sms;

namespace Kern.Testing;

/// <summary>
/// Scoped assertions over SMS messages captured by an <see cref="InMemorySmsTransport"/>.
/// Failure messages never echo phone numbers or message bodies (Rule 14).
/// </summary>
public sealed class KernSmsAssertions
{
    private readonly InMemorySmsTransport _transport;

    public KernSmsAssertions(InMemorySmsTransport transport)
    {
        ArgumentNullException.ThrowIfNull(transport);
        _transport = transport;
    }

    public IReadOnlyList<SmsMessage> SentMessages => _transport.SentMessages;

    public SmsMessage AssertSent(Func<SmsMessage, bool>? predicate = null)
    {
        IReadOnlyList<SmsMessage> snapshot = _transport.SentMessages;
        SmsMessage? match = snapshot.FirstOrDefault(message => predicate is null || predicate(message));

        if (match is null)
        {
            throw new KernAssertionException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Expected an SMS message to be sent, but no matching message was found ({snapshot.Count} recorded)."));
        }

        return match;
    }

    public SmsMessage AssertSentTo(string phoneNumber)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(phoneNumber);
        string target = phoneNumber.Trim();

        IReadOnlyList<SmsMessage> snapshot = _transport.SentMessages;
        SmsMessage? match = snapshot.FirstOrDefault(message =>
            string.Equals(message.To, target, StringComparison.Ordinal));

        if (match is null)
        {
            throw new KernAssertionException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Expected an SMS message to be sent to the specified recipient, but no matching message was found ({snapshot.Count} recorded)."));
        }

        return match;
    }

    public void AssertSentCount(int expectedCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(expectedCount);

        IReadOnlyList<SmsMessage> snapshot = _transport.SentMessages;
        if (snapshot.Count != expectedCount)
        {
            throw new KernAssertionException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Expected {expectedCount} SMS message(s) to be sent, but {snapshot.Count} were recorded."));
        }
    }

    public void AssertNothingSent()
    {
        IReadOnlyList<SmsMessage> snapshot = _transport.SentMessages;
        if (snapshot.Count > 0)
        {
            throw new KernAssertionException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Expected no SMS messages to be sent, but {snapshot.Count} message(s) were recorded."));
        }
    }

    public void Clear() => _transport.Clear();
}
