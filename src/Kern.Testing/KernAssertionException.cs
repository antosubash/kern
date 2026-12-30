namespace Kern.Testing;

/// <summary>
/// Exception thrown by <c>Kern.Testing</c> assertion helpers so the package remains test-runner agnostic.
/// </summary>
public sealed class KernAssertionException : Exception
{
    public KernAssertionException()
    {
    }

    public KernAssertionException(string message)
        : base(message)
    {
    }

    public KernAssertionException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
