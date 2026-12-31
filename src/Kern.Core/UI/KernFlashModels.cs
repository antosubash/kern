namespace Kern.Core.UI;

/// <summary>
/// Allowlisted flash message severity levels matching Rule 16 <c>/vendor/kern-ui/kern-ui.css</c> alert classes.
/// </summary>
public static class KernFlashLevel
{
    public const string Success = "success";
    public const string Info = "info";
    public const string Warning = "warning";
    public const string Error = "error";

    public static bool IsValid(string? level) =>
        string.Equals(level, Success, StringComparison.Ordinal) ||
        string.Equals(level, Info, StringComparison.Ordinal) ||
        string.Equals(level, Warning, StringComparison.Ordinal) ||
        string.Equals(level, Error, StringComparison.Ordinal);
}

/// <summary>
/// Immutable one-time status message carried across a single HTTP redirect.
/// </summary>
public sealed record KernFlashMessage(string Level, string Text);

/// <summary>
/// Configuration options for stateless, multi-node cookie-backed flash messages.
/// </summary>
public sealed class KernFlashOptions
{
    public const string DefaultCookieName = "__Kern.Flash";
    public const int DefaultMaxMessages = 5;
    public const int HardMaxMessages = 10;
    public const int DefaultMaxMessageLength = 280;
    public const int HardMaxMessageLength = 500;
    public const int DefaultMaxCookieBytes = 2048;
    public const int HardMaxCookieBytes = 4096;

    public string CookieName { get; set; } = DefaultCookieName;

    public int MaxMessages { get; set; } = DefaultMaxMessages;

    public int MaxMessageLength { get; set; } = DefaultMaxMessageLength;

    public int MaxCookieBytes { get; set; } = DefaultMaxCookieBytes;

    public TimeSpan CookieLifetime { get; set; } = TimeSpan.FromMinutes(5);
}

/// <summary>
/// Strict Rule 11 validation for flash options and individual flash messages.
/// </summary>
public static class KernFlashValidation
{
    public static void ValidateOptions(KernFlashOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string> errors = [];

        if (string.IsNullOrWhiteSpace(options.CookieName) ||
            options.CookieName.Any(static c => char.IsControl(c) || char.IsWhiteSpace(c) || c == ';'))
        {
            errors.Add("Flash: CookieName must be non-blank without whitespace, semicolons, or control characters.");
        }

        if (options.MaxMessages is < 1 or > KernFlashOptions.HardMaxMessages)
        {
            errors.Add($"Flash: MaxMessages must be between 1 and {KernFlashOptions.HardMaxMessages}.");
        }

        if (options.MaxMessageLength is < 1 or > KernFlashOptions.HardMaxMessageLength)
        {
            errors.Add($"Flash: MaxMessageLength must be between 1 and {KernFlashOptions.HardMaxMessageLength}.");
        }

        if (options.MaxCookieBytes is < 256 or > KernFlashOptions.HardMaxCookieBytes)
        {
            errors.Add($"Flash: MaxCookieBytes must be between 256 and {KernFlashOptions.HardMaxCookieBytes}.");
        }

        if (options.CookieLifetime <= TimeSpan.Zero || options.CookieLifetime > TimeSpan.FromHours(1))
        {
            errors.Add("Flash: CookieLifetime must be greater than zero and at most 1 hour.");
        }

        if (errors.Count > 0)
        {
            throw new KernStartupException(errors);
        }
    }

    public static KernFlashMessage ValidateMessage(string level, string text, KernFlashOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (!KernFlashLevel.IsValid(level))
        {
            throw new ArgumentException(
                $"Invalid flash level '{level}'. Expected one of: success, info, warning, error.",
                nameof(level));
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ArgumentException("Flash message text must not be blank.", nameof(text));
        }

        string trimmed = text.Trim();
        if (trimmed.Length > options.MaxMessageLength)
        {
            throw new ArgumentException(
                $"Flash message text exceeds maximum length of {options.MaxMessageLength} characters.",
                nameof(text));
        }

        foreach (char c in trimmed)
        {
            if (char.IsControl(c))
            {
                throw new ArgumentException("Flash message text must not contain control characters.", nameof(text));
            }
        }

        return new KernFlashMessage(level, trimmed);
    }
}
