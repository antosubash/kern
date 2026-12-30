namespace Kern.Core;

public sealed class KernStartupException : Exception
{
    public KernStartupException()
        : base("Kern startup failed.")
    {
        Errors = [];
    }

    public KernStartupException(string message)
        : base(message)
    {
        Errors = string.IsNullOrWhiteSpace(message) ? [] : [message];
    }

    public KernStartupException(string message, Exception innerException)
        : base(message, innerException)
    {
        Errors = string.IsNullOrWhiteSpace(message) ? [] : [message];
    }

    public KernStartupException(IReadOnlyList<string> errors)
        : base(FormatMessage(errors))
    {
        ArgumentNullException.ThrowIfNull(errors);
        Errors = [.. errors];
    }

    public IReadOnlyList<string> Errors { get; }

    private static string FormatMessage(IReadOnlyList<string> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);

        if (errors.Count == 0)
        {
            return "Kern startup failed.";
        }

        string noun = errors.Count == 1 ? "error" : "errors";
        string formatted = string.Join(
            Environment.NewLine,
            errors.Select(static error => $"  - {error}"));

        return $"Kern startup failed with {errors.Count} configuration {noun}:{Environment.NewLine}{formatted}";
    }
}
