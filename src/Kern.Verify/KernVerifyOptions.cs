namespace Kern.Verify;

public sealed class KernVerifyOptions
{
    public bool EnableFrameworkChecks { get; set; } = true;

    public IList<IKernVerifier> Verifiers { get; } = [];

    public KernAuthMatrixOptions AuthMatrix { get; } = new();

    public IList<string> SpecDirectories { get; } = [];

    public IList<string> SpecFiles { get; } = [];

    /// <summary>
    /// Optional factory overriding the default <see cref="Browser.PlaywrightBrowserVerifier"/>
    /// (for example, to inject <see cref="Browser.FakeBrowserVerifier"/> in unit tests).
    /// </summary>
    public Func<IServiceProvider, Browser.IBrowserVerifier>? BrowserVerifierFactory { get; set; }

    public KernVerifyOptions AddVerifier(IKernVerifier verifier)
    {
        ArgumentNullException.ThrowIfNull(verifier);
        Verifiers.Add(verifier);
        return this;
    }

    public KernVerifyOptions AddSpecDirectory(string directoryPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        SpecDirectories.Add(directoryPath);
        return this;
    }

    public KernVerifyOptions AddSpecFile(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        SpecFiles.Add(filePath);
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
