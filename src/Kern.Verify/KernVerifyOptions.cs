namespace Kern.Verify;

public sealed class KernVerifyOptions
{
    public bool EnableFrameworkChecks { get; set; } = true;

    public IList<IKernVerifier> Verifiers { get; } = [];

    public KernAuthMatrixOptions AuthMatrix { get; } = new();

    public KernVerifyOptions AddVerifier(IKernVerifier verifier)
    {
        ArgumentNullException.ThrowIfNull(verifier);
        Verifiers.Add(verifier);
        return this;
    }

    public KernVerifyOptions AddCheck(
        string feature,
        string name,
        string description,
        Func<KernVerifyContext, CancellationToken, Task<VerifyOutcome>> execute,
        VerifyCategory category = VerifyCategory.Feature)
    {
        ArgumentNullException.ThrowIfNull(execute);
        Verifiers.Add(new DelegateKernVerifier(feature, name, description, category, execute));
        return this;
    }

    public KernVerifyOptions ConfigureAuthMatrix(Action<KernAuthMatrixOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        AuthMatrix.Enabled = true;
        configure(AuthMatrix);
        return this;
    }
}
