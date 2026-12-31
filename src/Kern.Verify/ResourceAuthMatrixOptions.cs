namespace Kern.Verify;

/// <summary>
/// Declares expected authorization decisions for a single (resource, action, policy) tuple
/// across every configured <see cref="VerifyPersona"/> (including <see cref="VerifyPersona.AnonymousName"/>).
/// Missing persona expectations fail closed.
/// </summary>
public sealed class ResourceAuthMatrixRule
{
    public string Resource { get; set; } = string.Empty;

    public string Action { get; set; } = string.Empty;

    public string Policy { get; set; } = string.Empty;

    public Func<IServiceProvider, CancellationToken, Task<object?>>? ResourceFactory { get; set; }

    public IDictionary<string, bool> PersonaExpectations { get; } =
        new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
}
