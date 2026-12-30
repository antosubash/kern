using System.Globalization;
using Kern.Core.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Kern.Observability;

public static class KernObservabilityExtensions
{
    public static WebApplicationBuilder AddKernObservability(
        this WebApplicationBuilder builder,
        Action<KernObservabilityOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        ConfigureOpenTelemetry(builder.Services, builder.Logging, configure);
        return builder;
    }

    public static IServiceCollection AddKernObservability(
        this IServiceCollection services,
        Action<KernObservabilityOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        ConfigureOpenTelemetry(services, logging: null, configure);
        return services;
    }

    internal static string FormatRedactedEndpoint(Uri? endpoint)
    {
        if (endpoint is null)
        {
            return "(disabled)";
        }

        if (!endpoint.IsAbsoluteUri)
        {
            return "(invalid)";
        }

        // Defensively omit userinfo, path, query, and fragment even if called directly.
        string portPart = endpoint.IsDefaultPort
            ? string.Empty
            : $":{endpoint.Port.ToString(CultureInfo.InvariantCulture)}";

        return $"{endpoint.GetLeftPart(UriPartial.Scheme)}{endpoint.Host}{portPart}";
    }

    private static void ConfigureOpenTelemetry(
        IServiceCollection services,
        ILoggingBuilder? logging,
        Action<KernObservabilityOptions>? configure)
    {
        KernObservabilityOptions options = new();
        configure?.Invoke(options);
        KernObservabilityValidator.Validate(options);

        Uri? otlpEndpoint = KernObservabilityOptions.ResolveOtlpEndpoint(options, out _);
        string[] additionalSources = [.. options.AdditionalSources];
        string[] additionalMeters = [.. options.AdditionalMeters];
        string[] excludedPaths = [.. options.ExcludedPaths];

        services.AddSingleton(options);

        IOpenTelemetryBuilder otel = services
            .AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(
                options.ServiceName,
                serviceVersion: options.ServiceVersion));

        if (options.EnableTracing)
        {
            otel.WithTracing(tracing => ConfigureTracing(
                tracing,
                options,
                additionalSources,
                excludedPaths,
                otlpEndpoint));
        }

        if (options.EnableMetrics)
        {
            otel.WithMetrics(metrics => ConfigureMetrics(
                metrics,
                options,
                additionalMeters,
                otlpEndpoint));
        }

        if (options.EnableLogging)
        {
            if (logging is not null)
            {
                ConfigureLogging(logging, options, otlpEndpoint);
            }
            else
            {
                services.AddLogging(loggingBuilder => ConfigureLogging(loggingBuilder, options, otlpEndpoint));
            }
        }
    }

    private static void ConfigureTracing(
        TracerProviderBuilder tracing,
        KernObservabilityOptions options,
        string[] additionalSources,
        string[] excludedPaths,
        Uri? otlpEndpoint)
    {
        foreach (string source in KernDiagnostics.AllSourceNames)
        {
            tracing.AddSource(source);
        }

        foreach (string source in additionalSources)
        {
            tracing.AddSource(source);
        }

        if (options.EnableAspNetCoreInstrumentation)
        {
            tracing.AddAspNetCoreInstrumentation(asp =>
            {
                // Avoid attaching exception messages that may carry secrets or user data.
                asp.RecordException = false;
                asp.Filter = context => !IsExcludedPath(context.Request.Path.Value, excludedPaths);
            });
        }

        if (options.EnableHttpClientInstrumentation)
        {
            tracing.AddHttpClientInstrumentation(http => http.RecordException = false);
        }

        if (options.EnableNpgsqlInstrumentation)
        {
            tracing.AddNpgsql();
        }

        if (otlpEndpoint is not null)
        {
            tracing.AddOtlpExporter(exporter =>
            {
                exporter.Endpoint = otlpEndpoint;
                exporter.Protocol = options.OtlpProtocol;
            });
        }

        options.ConfigureTracing?.Invoke(tracing);
    }

    private static void ConfigureMetrics(
        MeterProviderBuilder metrics,
        KernObservabilityOptions options,
        string[] additionalMeters,
        Uri? otlpEndpoint)
    {
        foreach (string meter in KernDiagnostics.AllMeterNames)
        {
            metrics.AddMeter(meter);
        }

        foreach (string meter in additionalMeters)
        {
            metrics.AddMeter(meter);
        }

        if (options.EnableAspNetCoreInstrumentation)
        {
            metrics.AddAspNetCoreInstrumentation();
        }

        if (options.EnableHttpClientInstrumentation)
        {
            metrics.AddHttpClientInstrumentation();
        }

        if (options.EnableRuntimeInstrumentation)
        {
            metrics.AddRuntimeInstrumentation();
        }

        if (options.EnableNpgsqlInstrumentation)
        {
            metrics.AddNpgsqlInstrumentation();
        }

        if (otlpEndpoint is not null)
        {
            metrics.AddOtlpExporter(exporter =>
            {
                exporter.Endpoint = otlpEndpoint;
                exporter.Protocol = options.OtlpProtocol;
            });
        }

        options.ConfigureMetrics?.Invoke(metrics);
    }

    private static void ConfigureLogging(
        ILoggingBuilder logging,
        KernObservabilityOptions options,
        Uri? otlpEndpoint)
    {
        logging.AddOpenTelemetry(otelLogging =>
        {
            otelLogging.IncludeFormattedMessage = true;
            otelLogging.IncludeScopes = false;
            otelLogging.ParseStateValues = false;
            otelLogging.SetResourceBuilder(ResourceBuilder
                .CreateDefault()
                .AddService(options.ServiceName, serviceVersion: options.ServiceVersion));

            if (otlpEndpoint is not null)
            {
                otelLogging.AddOtlpExporter(exporter =>
                {
                    exporter.Endpoint = otlpEndpoint;
                    exporter.Protocol = options.OtlpProtocol;
                });
            }

            options.ConfigureLogging?.Invoke(otelLogging);
        });
    }

    private static bool IsExcludedPath(string? requestPath, string[] excludedPaths)
    {
        if (string.IsNullOrEmpty(requestPath) || excludedPaths.Length == 0)
        {
            return false;
        }

        foreach (string excluded in excludedPaths)
        {
            if (string.Equals(excluded, "/", StringComparison.Ordinal))
            {
                if (string.Equals(requestPath, "/", StringComparison.Ordinal))
                {
                    return true;
                }

                continue;
            }

            if (string.Equals(requestPath, excluded, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (requestPath.Length > excluded.Length
                && requestPath.StartsWith(excluded, StringComparison.OrdinalIgnoreCase)
                && requestPath[excluded.Length] == '/')
            {
                return true;
            }
        }

        return false;
    }
}
