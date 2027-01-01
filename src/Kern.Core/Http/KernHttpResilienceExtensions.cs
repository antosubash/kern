using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;

namespace Kern.Core.Http;

/// <summary>
/// Opinionated outbound HTTP resilience helpers built directly on
/// <c>Microsoft.Extensions.Http.Resilience</c> (<see cref="HttpStandardResilienceOptions"/>) (Rules 5 &amp; 8).
/// </summary>
public static class KernHttpResilienceExtensions
{
    public static readonly TimeSpan DefaultAttemptTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan DefaultTotalRequestTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan DefaultRetryDelay = TimeSpan.FromMilliseconds(250);
    public const int DefaultMaxRetryAttempts = 2;

    /// <summary>
    /// Attaches <c>Microsoft.Extensions.Http.Resilience</c>'s standard resilience pipeline
    /// (total timeout, jittered exponential retry, circuit breaker, and per-attempt timeout)
    /// with Kern's bounded production defaults.
    /// </summary>
    public static IHttpStandardResiliencePipelineBuilder AddKernStandardResilience(
        this IHttpClientBuilder builder,
        Action<HttpStandardResilienceOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.AddStandardResilienceHandler(options =>
        {
            options.AttemptTimeout.Timeout = DefaultAttemptTimeout;
            options.TotalRequestTimeout.Timeout = DefaultTotalRequestTimeout;
            options.Retry.MaxRetryAttempts = DefaultMaxRetryAttempts;
            options.Retry.Delay = DefaultRetryDelay;
            options.Retry.UseJitter = true;
            options.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(
                Math.Max(30, DefaultAttemptTimeout.TotalSeconds * 2));

            configure?.Invoke(options);
        });
    }

    public static void ApplyBoundedTimeouts(
        HttpStandardResilienceOptions options,
        TimeSpan attemptTimeout,
        bool disableRetriesForUnsafeMethods)
    {
        ArgumentNullException.ThrowIfNull(options);

        TimeSpan effectiveAttempt = attemptTimeout > TimeSpan.Zero ? attemptTimeout : DefaultAttemptTimeout;
        TimeSpan totalTimeout = disableRetriesForUnsafeMethods
            ? effectiveAttempt
            : TimeSpan.FromTicks(effectiveAttempt.Ticks * 3);
        TimeSpan samplingDuration = TimeSpan.FromSeconds(Math.Max(30, effectiveAttempt.TotalSeconds * 2));

        options.AttemptTimeout.Timeout = effectiveAttempt;
        options.TotalRequestTimeout.Timeout = totalTimeout;
        options.CircuitBreaker.SamplingDuration = samplingDuration;

        if (disableRetriesForUnsafeMethods)
        {
            options.Retry.DisableForUnsafeHttpMethods();
        }
    }
}
