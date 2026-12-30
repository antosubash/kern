using Kern.Core;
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
    public KernVerifyContext(
        IServiceProvider services,
        HttpClient http,
        TimeProvider timeProvider,
        KernOptions appOptions,
        VerifyRunOptions runOptions,
        KernVerifyOptions verifyOptions,
        WebApplication? app = null)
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
    }

    public IServiceProvider Services { get; }

    public HttpClient Http { get; }

    public TimeProvider TimeProvider { get; }

    public KernOptions AppOptions { get; }

    public VerifyRunOptions RunOptions { get; }

    public KernVerifyOptions VerifyOptions { get; }

    public WebApplication? App { get; }

    public VerifyEvidenceCollector Evidence { get; } = new();
}
