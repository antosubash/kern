using Kern.Core;
using Kern.Verify.Browser;
using Microsoft.AspNetCore.Builder;

namespace Kern.Verify;

public sealed class VerifyEvidenceCollector
{
    private readonly List<VerifyEvidenceItem> _items = [];

    public IReadOnlyList<VerifyEvidenceItem> Items => _items;

    public VerifyEvidenceCollector Add(string key, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        _items.Add(new VerifyEvidenceItem(key, VerifySecretRedactor.RedactValue(key, value ?? string.Empty)));
        return this;
    }

    public VerifyEvidenceCollector Add(string key, object? value) =>
        Add(key, value?.ToString() ?? string.Empty);
}

public sealed class KernVerifyContext
{
    private readonly IBrowserVerifier? _browserVerifier;
    private readonly Func<CancellationToken, Task<(Uri BaseUrl, IServiceProvider Services)>>? _resolveBrowserTargetAsync;

    public KernVerifyContext(
        IServiceProvider services,
        HttpClient http,
        TimeProvider timeProvider,
        KernOptions appOptions,
        VerifyRunOptions runOptions,
        KernVerifyOptions verifyOptions,
        WebApplication? app = null,
        IBrowserVerifier? browserVerifier = null,
        Func<CancellationToken, Task<(Uri BaseUrl, IServiceProvider Services)>>? resolveBrowserTargetAsync = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(appOptions);
        ArgumentNullException.ThrowIfNull(runOptions);
        ArgumentNullException.ThrowIfNull(verifyOptions);

        Services = services;
        Http = http;
        TimeProvider = timeProvider;
        AppOptions = appOptions;
        RunOptions = runOptions;
        VerifyOptions = verifyOptions;
        App = app;
        _browserVerifier = browserVerifier;
        _resolveBrowserTargetAsync = resolveBrowserTargetAsync;
    }

    public IServiceProvider Services { get; }

    public HttpClient Http { get; }

    public TimeProvider TimeProvider { get; }

    public KernOptions AppOptions { get; }

    public VerifyRunOptions RunOptions { get; }

    public KernVerifyOptions VerifyOptions { get; }

    public WebApplication? App { get; }

    public VerifyEvidenceCollector Evidence { get; } = new();

    public Task<(Uri BaseUrl, IServiceProvider Services)> ResolveBrowserTargetAsync(CancellationToken cancellationToken)
    {
        if (_resolveBrowserTargetAsync is null)
        {
            throw new InvalidOperationException("No browser target resolver is configured for this verification run.");
        }

        return _resolveBrowserTargetAsync(cancellationToken);
    }

    public async Task<BrowserCheckResult> CheckBrowserPageAsync(
        BrowserCheckRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (_browserVerifier is null || _resolveBrowserTargetAsync is null)
        {
            return BrowserCheckResult.Unavailable("No browser verifier is configured for this verification run.");
        }

        (Uri baseUrl, _) = await _resolveBrowserTargetAsync(cancellationToken);
        return await _browserVerifier.CheckPageAsync(baseUrl, request, cancellationToken);
    }
}
