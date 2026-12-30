using System.Text.RegularExpressions;
using Kern.Core;

namespace Kern.Observability;

public static partial class KernObservabilityValidator
{
    private const int _maxServiceNameLength = 128;
    private const int _maxServiceVersionLength = 64;
    private const int _maxInstrumentNameLength = 128;

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex ServiceNamePattern();

    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9._-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex InstrumentNamePattern();

    public static IReadOnlyList<string> CollectErrors(KernObservabilityOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string> errors = [];

        ValidateServiceName(options.ServiceName, errors);
        ValidateServiceVersion(options.ServiceVersion, errors);

        if (options.OtlpEndpoint is not null)
        {
            ValidateEndpointUri(options.OtlpEndpoint, "OtlpEndpoint", errors);
        }
        else if (options.UseEnvironmentOtlpEndpoint)
        {
            _ = KernObservabilityOptions.ResolveOtlpEndpoint(options, out string? envError);
            if (envError is not null)
            {
                errors.Add(envError);
            }
        }

        if (!Enum.IsDefined(options.OtlpProtocol))
        {
            errors.Add($"OtlpProtocol value '{options.OtlpProtocol}' is not defined.");
        }

        ValidateInstrumentNames(options.AdditionalSources, "AdditionalSources", errors);
        ValidateInstrumentNames(options.AdditionalMeters, "AdditionalMeters", errors);
        ValidateExcludedPaths(options.ExcludedPaths, errors);

        return errors;
    }

    public static void Validate(KernObservabilityOptions options)
    {
        IReadOnlyList<string> errors = CollectErrors(options);
        if (errors.Count > 0)
        {
            throw new KernStartupException(errors);
        }
    }

    private static void ValidateServiceName(string? serviceName, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(serviceName))
        {
            errors.Add("ServiceName must not be null, empty, or whitespace.");
            return;
        }

        if (serviceName.Length > _maxServiceNameLength)
        {
            errors.Add($"ServiceName length must not exceed {_maxServiceNameLength} characters.");
        }

        if (!ServiceNamePattern().IsMatch(serviceName))
        {
            errors.Add("ServiceName must match '^[A-Za-z0-9][A-Za-z0-9._-]*$'.");
        }
    }

    private static void ValidateServiceVersion(string? serviceVersion, List<string> errors)
    {
        if (serviceVersion is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(serviceVersion))
        {
            errors.Add("ServiceVersion must not be empty or whitespace when specified.");
            return;
        }

        if (serviceVersion.Length > _maxServiceVersionLength)
        {
            errors.Add($"ServiceVersion length must not exceed {_maxServiceVersionLength} characters.");
        }
    }

    private static void ValidateEndpointUri(Uri endpoint, string name, List<string> errors)
    {
        if (!endpoint.IsAbsoluteUri || !KernObservabilityOptions.IsHttpOrHttps(endpoint))
        {
            errors.Add($"{name} must be an absolute http or https URI.");
            return;
        }

        if (!string.IsNullOrEmpty(endpoint.UserInfo))
        {
            errors.Add($"{name} must not contain userinfo credentials.");
        }
    }

    private static void ValidateInstrumentNames(
        IReadOnlyList<string> names,
        string optionName,
        List<string> errors)
    {
        for (int index = 0; index < names.Count; index++)
        {
            string? value = names[index];
            if (string.IsNullOrWhiteSpace(value))
            {
                errors.Add($"{optionName}[{index}] must not be blank.");
                continue;
            }

            if (value.Length > _maxInstrumentNameLength)
            {
                errors.Add($"{optionName}[{index}] length must not exceed {_maxInstrumentNameLength} characters.");
            }

            if (!InstrumentNamePattern().IsMatch(value))
            {
                errors.Add($"{optionName}[{index}] must match '^[A-Za-z][A-Za-z0-9._-]*$'.");
            }
        }
    }

    private static void ValidateExcludedPaths(IReadOnlyList<string> paths, List<string> errors)
    {
        for (int index = 0; index < paths.Count; index++)
        {
            string? path = paths[index];
            if (string.IsNullOrWhiteSpace(path))
            {
                errors.Add($"ExcludedPaths[{index}] must not be blank.");
                continue;
            }

            if (!path.StartsWith('/', StringComparison.Ordinal))
            {
                errors.Add($"ExcludedPaths[{index}] must start with '/'.");
            }

            if (path.Contains('?', StringComparison.Ordinal) || path.Contains('#', StringComparison.Ordinal))
            {
                errors.Add($"ExcludedPaths[{index}] must not contain '?' or '#'.");
            }
        }
    }
}
