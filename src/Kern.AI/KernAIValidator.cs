using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Kern.Core;
using Kern.Data;

namespace Kern.AI;

public static partial class KernAIValidator
{
    internal const int MinApprovalRounds = 1;
    internal const int MaxApprovalRounds = 64;

    internal static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    [GeneratedRegex(@"\A[a-z][a-z0-9:._-]{1,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex AgentNamePattern();

    [GeneratedRegex(@"\A[a-z][a-z0-9._-]{1,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex McpServerNamePattern();

    [GeneratedRegex(@"\A[a-z][a-z0-9:._-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex StepPrefixPattern();

    public static void Validate(KernAIOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string> errors = [];

        ValidatePostgresConnectionString(options.PostgresConnectionString, errors);

        if (options.MaxApprovalRounds is < MinApprovalRounds or > MaxApprovalRounds)
        {
            errors.Add($"MaxApprovalRounds must be between {MinApprovalRounds} and {MaxApprovalRounds}.");
        }

        if (options.DefaultApprovalTimeout <= TimeSpan.Zero)
        {
            errors.Add("DefaultApprovalTimeout must be greater than zero.");
        }

        ValidateAgents(options.Agents, errors);
        ValidateMcpServers(options.McpServers, errors);

        if (errors.Count > 0)
        {
            throw new KernStartupException(errors);
        }
    }

    public static bool IsValidAgentName(string? name) =>
        !string.IsNullOrEmpty(name) && AgentNamePattern().IsMatch(name);

    public static bool IsValidMcpServerName(string? name) =>
        !string.IsNullOrEmpty(name) && McpServerNamePattern().IsMatch(name);

    public static bool IsValidStepPrefix(string? prefix) =>
        !string.IsNullOrEmpty(prefix) && StepPrefixPattern().IsMatch(prefix);

    public static bool IsAllowedEndpointUri(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri)
        {
            return false;
        }

        if (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) && uri.IsLoopback;
    }

    private static void ValidatePostgresConnectionString(string? connectionString, List<string> errors)
    {
        if (connectionString is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            errors.Add("PostgresConnectionString must not be empty or whitespace when specified.");
            return;
        }

        try
        {
            KernPostgresValidator.Validate(new KernPostgresOptions
            {
                ConnectionString = connectionString,
            });
        }
        catch (InvalidOperationException ex)
        {
            // KernPostgresValidator never echoes raw connection string keys or values.
            errors.Add(ex.Message);
        }
    }

    private static void ValidateAgents(IList<KernAgentRegistration> agents, List<string> errors)
    {
        HashSet<string> seenNames = new(StringComparer.Ordinal);

        for (int i = 0; i < agents.Count; i++)
        {
            KernAgentRegistration? registration = agents[i];
            if (registration is null)
            {
                errors.Add($"Agents[{i}] must not be null.");
                continue;
            }

            if (!IsValidAgentName(registration.Name))
            {
                errors.Add($"Agents[{i}].Name '{registration.Name}' must match '^[a-z][a-z0-9:._-]{{1,63}}$'.");
            }
            else if (!seenNames.Add(registration.Name))
            {
                errors.Add($"Agents[{i}].Name '{registration.Name}' is already registered.");
            }

            if (registration.Factory is null)
            {
                errors.Add($"Agents[{i}].Factory must not be null.");
            }
        }
    }

    private static void ValidateMcpServers(IList<KernMcpServerOptions> servers, List<string> errors)
    {
        HashSet<string> seenNames = new(StringComparer.Ordinal);

        for (int i = 0; i < servers.Count; i++)
        {
            KernMcpServerOptions? server = servers[i];
            if (server is null)
            {
                errors.Add($"McpServers[{i}] must not be null.");
                continue;
            }

            string label = $"McpServers[{i}]";
            if (!IsValidMcpServerName(server.Name))
            {
                errors.Add($"{label}.Name '{server.Name}' must match '^[a-z][a-z0-9._-]{{1,63}}$'.");
            }
            else
            {
                label = $"McpServers[{i}] ('{server.Name}')";
                if (!seenNames.Add(server.Name))
                {
                    errors.Add($"{label} is already registered.");
                }
            }

            ValidateMcpTransport(server, label, errors);
            ValidateMcpHeaders(server, label, errors);
            ValidateToolNameSet(server.AllowedTools, $"{label}.AllowedTools", errors);
            ValidateToolNameSet(server.AutoApprovedTools, $"{label}.AutoApprovedTools", errors);
        }
    }

    private static void ValidateMcpTransport(KernMcpServerOptions server, string label, List<string> errors)
    {
        int transportCount = 0;
        if (server.Endpoint is not null)
        {
            transportCount++;
        }

        if (server.Command is not null)
        {
            transportCount++;
        }

        if (server.TransportFactory is not null)
        {
            transportCount++;
        }

        if (transportCount != 1)
        {
            errors.Add($"{label} must configure exactly one transport: Endpoint, Command, or TransportFactory.");
        }

        if (server.Endpoint is not null && !IsAllowedEndpointUri(server.Endpoint))
        {
            // Do not echo the URI because it may contain userinfo or query tokens.
            errors.Add($"{label}.Endpoint must be an absolute https URI, or http only for loopback hosts.");
        }

        if (server.Command is not null && string.IsNullOrWhiteSpace(server.Command))
        {
            errors.Add($"{label}.Command must not be empty or whitespace.");
        }

        if (server.Command is null && server.Arguments.Count > 0)
        {
            errors.Add($"{label}.Arguments can only be configured when Command is set.");
        }

        for (int a = 0; a < server.Arguments.Count; a++)
        {
            if (server.Arguments[a] is null)
            {
                errors.Add($"{label}.Arguments[{a}] must not be null.");
            }
        }
    }

    private static void ValidateMcpHeaders(KernMcpServerOptions server, string label, List<string> errors)
    {
        if (server.Headers.Count == 0)
        {
            return;
        }

        if (server.Endpoint is null)
        {
            errors.Add($"{label}.Headers can only be configured when Endpoint is set.");
        }

        bool hasBlankKey = false;
        bool hasBlankValue = false;

        foreach (KeyValuePair<string, string> header in server.Headers)
        {
            if (string.IsNullOrWhiteSpace(header.Key))
            {
                hasBlankKey = true;
            }

            if (string.IsNullOrWhiteSpace(header.Value))
            {
                hasBlankValue = true;
            }
        }

        if (hasBlankKey)
        {
            errors.Add($"{label}.Headers must not contain empty or whitespace header names.");
        }

        if (hasBlankValue)
        {
            // Never echo header values in startup errors.
            errors.Add($"{label}.Headers must not contain empty or whitespace header values.");
        }
    }

    private static void ValidateToolNameSet(ISet<string>? names, string label, List<string> errors)
    {
        if (names is null)
        {
            return;
        }

        foreach (string? name in names)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                errors.Add($"{label} must not contain null, empty, or whitespace tool names.");
                return;
            }
        }
    }
}
