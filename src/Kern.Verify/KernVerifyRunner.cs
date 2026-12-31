using Kern.Core;
using Kern.Verify.Verifiers;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Verify;

public sealed class VerifyFilterException : Exception
{
    public VerifyFilterException()
    {
    }

    public VerifyFilterException(string message)
        : base(message)
    {
    }

    public VerifyFilterException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

public sealed class KernVerifyRunner
{
    public const int CurrentSchemaVersion = 1;

    private readonly KernVerifyOptions _verifyOptions;
    private readonly TimeProvider _timeProvider;

    public KernVerifyRunner(KernVerifyOptions verifyOptions, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(verifyOptions);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _verifyOptions = verifyOptions;
        _timeProvider = timeProvider;
    }

    public IReadOnlyList<IKernVerifier> GetVerifiers(IServiceProvider? services = null)
    {
        List<IKernVerifier> all = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        if (_verifyOptions.EnableFrameworkChecks)
        {
            foreach (IKernVerifier builtIn in CreateBuiltInVerifiers())
            {
                if (seen.Add(builtIn.Name))
                {
                    all.Add(builtIn);
                }
            }
        }

        if (_verifyOptions.AuthMatrix.Enabled)
        {
            AuthMatrixVerifier matrixVerifier = new();
            if (seen.Add(matrixVerifier.Name))
            {
                all.Add(matrixVerifier);
            }
        }

        foreach (IKernVerifier configured in _verifyOptions.Verifiers)
        {
            if (seen.Add(configured.Name))
            {
                all.Add(configured);
            }
        }

        if (_verifyOptions.SpecDirectories.Count > 0 || _verifyOptions.SpecFiles.Count > 0)
        {
            (IReadOnlyList<Specs.LoadedVerifySpec> specs, _) =
                Specs.VerifySpecLoader.LoadAll(_verifyOptions.SpecDirectories, _verifyOptions.SpecFiles);
            foreach (Specs.LoadedVerifySpec spec in specs)
            {
                Specs.SpecKernVerifier specVerifier = new(spec);
                if (seen.Add(specVerifier.Name))
                {
                    all.Add(specVerifier);
                }
            }
        }

        if (services is not null)
        {
            foreach (IKernVerifier registered in services.GetServices<IKernVerifier>())
            {
                if (seen.Add(registered.Name))
                {
                    all.Add(registered);
                }
            }
        }

        return all;
    }

    public static IReadOnlyList<IKernVerifier> SelectVerifiers(
        IReadOnlyList<IKernVerifier> allVerifiers,
        VerifyRunOptions runOptions)
    {
        ArgumentNullException.ThrowIfNull(allVerifiers);
        ArgumentNullException.ThrowIfNull(runOptions);

        HashSet<string> knownFeatures = new(
            allVerifiers.Select(static verifier => verifier.Feature),
            StringComparer.OrdinalIgnoreCase);

        if (runOptions.Features.Count > 0)
        {
            List<string> unknown = [.. runOptions.Features
                .Where(feature => !knownFeatures.Contains(feature))
                .Distinct(StringComparer.OrdinalIgnoreCase)];

            if (unknown.Count > 0)
            {
                string available = string.Join(", ", knownFeatures.Order(StringComparer.OrdinalIgnoreCase));
                throw new VerifyFilterException(
                    $"Unknown feature filter(s): {string.Join(", ", unknown)}. Available features: {available}.");
            }
        }

        HashSet<string>? featureFilter = runOptions.Features.Count > 0
            ? new HashSet<string>(runOptions.Features, StringComparer.OrdinalIgnoreCase)
            : null;

        return [.. allVerifiers.Where(verifier =>
            (featureFilter is null || featureFilter.Contains(verifier.Feature))
            && (runOptions.Category is null || verifier.Category == runOptions.Category.Value))];
    }

    public Task<VerifyReport> RunAsync(
        KernOptions appOptions,
        VerifyRunOptions runOptions,
        IServiceProvider? hostServices = null,
        IVerifyHttpTransport? transportOverride = null,
        CancellationToken cancellationToken = default) =>
        RunAsync(appOptions, runOptions, hostServices, transportOverride, hostApp: null, cancellationToken);

    public async Task<VerifyReport> RunAsync(
        KernOptions appOptions,
        VerifyRunOptions runOptions,
        IServiceProvider? hostServices,
        IVerifyHttpTransport? transportOverride,
        Microsoft.AspNetCore.Builder.WebApplication? hostApp,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(appOptions);
        ArgumentNullException.ThrowIfNull(runOptions);

        long totalStart = _timeProvider.GetTimestamp();

        IVerifyHttpTransport transport = transportOverride ?? await CreateTransportAsync(
            appOptions,
            runOptions,
            hostServices,
            hostApp,
            cancellationToken);

        bool ownsTransport = transportOverride is null;
        await using Browser.IBrowserVerifier browserVerifier = CreateBrowserVerifier(transport.Services);

        Browser.EphemeralLoopbackHost? loopbackHost = null;

        async Task<(Uri BaseUrl, IServiceProvider Services)> ResolveBrowserTargetAsync(CancellationToken ct)
        {
            if (runOptions.BaseUrl is not null)
            {
                return (runOptions.BaseUrl, transport.Services);
            }

            loopbackHost ??= await Browser.EphemeralLoopbackHost.StartAsync(appOptions, ct);
            return (loopbackHost.BaseUrl, loopbackHost.Services);
        }

        try
        {
            IReadOnlyList<IKernVerifier> allVerifiers = GetVerifiers(transport.Services);
            IReadOnlyList<IKernVerifier> selected = SelectVerifiers(allVerifiers, runOptions);

            List<VerifyCheckReport> results = new(selected.Count);
            foreach (IKernVerifier verifier in selected)
            {
                if (runOptions.SkipBrowser && verifier.Category == VerifyCategory.Browser)
                {
                    results.Add(new VerifyCheckReport(
                        verifier.Feature,
                        verifier.Name,
                        verifier.Description,
                        verifier.Category,
                        VerifyStatus.Skipped,
                        0,
                        "Skipped because --no-browser was specified.",
                        []));
                    continue;
                }

                VerifyCheckReport checkReport = await ExecuteSingleAsync(
                    verifier,
                    transport,
                    appOptions,
                    runOptions,
                    browserVerifier,
                    ResolveBrowserTargetAsync,
                    cancellationToken);

                results.Add(checkReport);
            }

            double totalDurationMs = Math.Round(_timeProvider.GetElapsedTime(totalStart).TotalMilliseconds, 2);
            int passed = results.Count(static r => r.Status == VerifyStatus.Passed);
            int failed = results.Count(static r => r.Status == VerifyStatus.Failed);
            int skipped = results.Count(static r => r.Status == VerifyStatus.Skipped);

            VerifySummary summary = new(results.Count, passed, failed, skipped, totalDurationMs);
            VerifyReport report = new(
                CurrentSchemaVersion,
                failed == 0,
                _timeProvider.GetUtcNow(),
                transport.TargetDescription,
                summary,
                results);

            IKernVerifyReportStore? reportStore =
                hostServices?.GetService<IKernVerifyReportStore>()
                ?? transport.Services.GetService<IKernVerifyReportStore>();
            reportStore?.Record(report);

            return report;
        }
        finally
        {
            if (loopbackHost is not null)
            {
                await loopbackHost.DisposeAsync();
            }

            if (ownsTransport)
            {
                await transport.DisposeAsync();
            }
        }
    }

    private async Task<VerifyCheckReport> ExecuteSingleAsync(
        IKernVerifier verifier,
        IVerifyHttpTransport transport,
        KernOptions appOptions,
        VerifyRunOptions runOptions,
        Browser.IBrowserVerifier browserVerifier,
        Func<CancellationToken, Task<(Uri BaseUrl, IServiceProvider Services)>> resolveBrowserTargetAsync,
        CancellationToken cancellationToken)
    {
        long checkStart = _timeProvider.GetTimestamp();

        await using AsyncServiceScope scope = transport.Services.CreateAsyncScope();
        using HttpClient httpClient = transport.CreateClient();

        KernVerifyContext context = new(
            scope.ServiceProvider,
            httpClient,
            _timeProvider,
            appOptions,
            runOptions,
            _verifyOptions,
            transport.App,
            browserVerifier,
            resolveBrowserTargetAsync);

        VerifyOutcome outcome;
        try
        {
            outcome = await verifier.VerifyAsync(context, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Verification runner intentionally isolates unexpected verifier exceptions into structured failure reports.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            outcome = VerifyOutcome.Fail(
                $"Unhandled exception: {ex.Message}",
                [new VerifyEvidenceItem("exceptionType", ex.GetType().Name)]);
        }

        double durationMs = Math.Round(_timeProvider.GetElapsedTime(checkStart).TotalMilliseconds, 2);
        List<VerifyEvidenceItem> mergedEvidence = [.. context.Evidence.Items];
        foreach (VerifyEvidenceItem item in outcome.Evidence)
        {
            mergedEvidence.Add(item);
        }

        return new VerifyCheckReport(
            verifier.Feature,
            verifier.Name,
            verifier.Description,
            verifier.Category,
            outcome.Status,
            durationMs,
            outcome.Message,
            mergedEvidence,
            outcome.MatrixCells);
    }

    private static async Task<IVerifyHttpTransport> CreateTransportAsync(
        KernOptions appOptions,
        VerifyRunOptions runOptions,
        IServiceProvider? hostServices,
        Microsoft.AspNetCore.Builder.WebApplication? hostApp,
        CancellationToken cancellationToken)
    {
        if (runOptions.BaseUrl is not null)
        {
            if (hostServices is null)
            {
                throw new InvalidOperationException("Host services are required when running against a live --url target.");
            }

            return new LiveVerifyTransport(hostServices, runOptions.BaseUrl, hostApp);
        }

        return await InProcessVerifyTransport.StartAsync(appOptions, cancellationToken);
    }

    private Browser.IBrowserVerifier CreateBrowserVerifier(IServiceProvider services)
    {
        if (_verifyOptions.BrowserVerifierFactory is not null)
        {
            return _verifyOptions.BrowserVerifierFactory(services);
        }

        return new Browser.PlaywrightBrowserVerifier();
    }

    private static IReadOnlyList<IKernVerifier> CreateBuiltInVerifiers() =>
    [
        new HealthFrameworkVerifier(),
        new RoutesFrameworkVerifier(),
        new AuthRegistrationVerifier(),
        new InertiaProtocolVerifier(),
        new OpenApiResponseVerifier(),
        new SecurityHeadersVerifier(),
    ];
}
