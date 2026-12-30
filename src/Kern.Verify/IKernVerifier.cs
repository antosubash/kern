namespace Kern.Verify;

/// <summary>
/// A deterministic, evidence-bearing verification check for a framework subsystem or application feature.
/// </summary>
public interface IKernVerifier
{
    string Feature { get; }

    string Name { get; }

    string Description { get; }

    VerifyCategory Category { get; }

    Task<VerifyOutcome> VerifyAsync(KernVerifyContext context, CancellationToken cancellationToken);
}

internal sealed class DelegateKernVerifier : IKernVerifier
{
    private readonly Func<KernVerifyContext, CancellationToken, Task<VerifyOutcome>> _execute;

    public DelegateKernVerifier(
        string feature,
        string name,
        string description,
        VerifyCategory category,
        Func<KernVerifyContext, CancellationToken, Task<VerifyOutcome>> execute)
    {
        Feature = feature;
        Name = name;
        Description = description;
        Category = category;
        _execute = execute;
    }

    public string Feature { get; }

    public string Name { get; }

    public string Description { get; }

    public VerifyCategory Category { get; }

    public Task<VerifyOutcome> VerifyAsync(KernVerifyContext context, CancellationToken cancellationToken) =>
        _execute(context, cancellationToken);
}
