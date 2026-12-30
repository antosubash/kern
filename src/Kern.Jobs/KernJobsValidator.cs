using System.Text.RegularExpressions;
using Kern.Core;
using Kern.Data;
using Kern.Jobs.Ticks;
using Kern.Jobs.Workflows;

namespace Kern.Jobs;

public static partial class KernJobsValidator
{
    internal const string ReservedWorkflowAdvanceJobName = "kern.workflow.advance";

    [GeneratedRegex("^[a-z][a-z0-9:._-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    [GeneratedRegex("^[a-zA-Z0-9._-]{16,128}$", RegexOptions.CultureInvariant)]
    private static partial Regex TokenIdPattern();

    public static void Validate(KernJobsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string> errors = [];

        if (!IsValidQueueName(options.DefaultQueue))
        {
            errors.Add($"DefaultQueue '{options.DefaultQueue}' must match '^[a-z][a-z0-9:._-]*$'.");
        }

        if (string.IsNullOrWhiteSpace(options.WorkerId))
        {
            errors.Add("WorkerId must not be null, empty, or whitespace.");
        }

        if (options.MaxConcurrency <= 0)
        {
            errors.Add("MaxConcurrency must be greater than 0.");
        }

        if (options.BatchSize <= 0)
        {
            errors.Add("BatchSize must be greater than 0.");
        }

        if (options.Lease <= TimeSpan.Zero)
        {
            errors.Add("Lease must be greater than zero.");
        }

        if (options.Heartbeat <= TimeSpan.Zero)
        {
            errors.Add("Heartbeat must be greater than zero.");
        }

        if (options.Lease > TimeSpan.Zero && options.Heartbeat > TimeSpan.Zero && options.Heartbeat >= options.Lease)
        {
            errors.Add("Heartbeat must be less than Lease.");
        }

        if (options.ReapInterval <= TimeSpan.Zero)
        {
            errors.Add("ReapInterval must be greater than zero.");
        }

        if (options.IdlePollMin <= TimeSpan.Zero)
        {
            errors.Add("IdlePollMin must be greater than zero.");
        }

        if (options.IdlePollMax < options.IdlePollMin)
        {
            errors.Add("IdlePollMax must be greater than or equal to IdlePollMin.");
        }

        ValidatePostgresConnectionString(options.PostgresConnectionString, errors);
        ValidateJobs(options.Jobs, errors);
        ValidateWorkflows(options.Workflows, errors);
        ValidateTicks(options.Ticks, errors);

        if (errors.Count > 0)
        {
            throw new KernStartupException(errors);
        }
    }

    internal static bool IsValidQueueName(string? name) => IsValidName(name);

    internal static bool IsValidName(string? name) =>
        !string.IsNullOrEmpty(name) && NamePattern().IsMatch(name);

    internal static bool IsValidTokenId(string? tokenId) =>
        !string.IsNullOrEmpty(tokenId) && TokenIdPattern().IsMatch(tokenId);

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
                ConnectionString = connectionString
            });
        }
        catch (InvalidOperationException ex)
        {
            // KernPostgresValidator never echoes raw connection string keys or values.
            errors.Add(ex.Message);
        }
    }

    private static void ValidateJobs(IList<KernJobRegistration> jobs, List<string> errors)
    {
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        HashSet<Type> jobTypes = [];

        for (int i = 0; i < jobs.Count; i++)
        {
            KernJobRegistration? job = jobs[i];
            if (job is null)
            {
                errors.Add($"Jobs[{i}] must not be null.");
                continue;
            }

            if (!IsValidName(job.Name))
            {
                errors.Add($"Jobs[{i}].Name '{job.Name}' must match '^[a-z][a-z0-9:._-]*$'.");
            }
            else if (string.Equals(job.Name, ReservedWorkflowAdvanceJobName, StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"Jobs[{i}].Name '{job.Name}' is reserved for internal workflow dispatch.");
            }
            else if (!names.Add(job.Name))
            {
                errors.Add($"Jobs[{i}].Name '{job.Name}' is duplicated (names are case-insensitive).");
            }

            if (job.JobType is null)
            {
                errors.Add($"Jobs[{i}].JobType must not be null.");
            }
            else if (!jobTypes.Add(job.JobType))
            {
                errors.Add($"Jobs[{i}].JobType '{job.JobType.Name}' is registered more than once.");
            }

            if (job.HandlerType is null)
            {
                errors.Add($"Jobs[{i}].HandlerType must not be null.");
            }

            if (job.Options is null)
            {
                errors.Add($"Jobs[{i}].Options must not be null.");
                continue;
            }

            if (job.Options.MaxAttempts <= 0)
            {
                errors.Add($"Jobs[{i}].Options.MaxAttempts must be greater than 0.");
            }

            if (!IsValidQueueName(job.Options.Queue))
            {
                errors.Add($"Jobs[{i}].Options.Queue '{job.Options.Queue}' must match '^[a-z][a-z0-9:._-]*$'.");
            }

            if (job.Options.Backoff is null)
            {
                errors.Add($"Jobs[{i}].Options.Backoff must not be null.");
            }
            else
            {
                for (int b = 0; b < job.Options.Backoff.Count; b++)
                {
                    if (job.Options.Backoff[b] < TimeSpan.Zero)
                    {
                        errors.Add($"Jobs[{i}].Options.Backoff[{b}] must not be negative.");
                    }
                }
            }

            if (job.Options.Timeout is { } timeout && timeout <= TimeSpan.Zero)
            {
                errors.Add($"Jobs[{i}].Options.Timeout must be greater than zero when specified.");
            }
        }
    }

    private static void ValidateWorkflows(IList<KernWorkflowRegistration> workflows, List<string> errors)
    {
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        HashSet<Type> workflowTypes = [];

        for (int i = 0; i < workflows.Count; i++)
        {
            KernWorkflowRegistration? workflow = workflows[i];
            if (workflow is null)
            {
                errors.Add($"Workflows[{i}] must not be null.");
                continue;
            }

            if (!IsValidName(workflow.Name))
            {
                errors.Add($"Workflows[{i}].Name '{workflow.Name}' must match '^[a-z][a-z0-9:._-]*$'.");
            }
            else if (!names.Add(workflow.Name))
            {
                errors.Add($"Workflows[{i}].Name '{workflow.Name}' is duplicated (names are case-insensitive).");
            }

            if (workflow.WorkflowType is null)
            {
                errors.Add($"Workflows[{i}].WorkflowType must not be null.");
            }
            else if (!workflowTypes.Add(workflow.WorkflowType))
            {
                errors.Add($"Workflows[{i}].WorkflowType '{workflow.WorkflowType.Name}' is registered more than once.");
            }

            if (workflow.HandlerType is null)
            {
                errors.Add($"Workflows[{i}].HandlerType must not be null.");
            }

            if (workflow.Options is null)
            {
                errors.Add($"Workflows[{i}].Options must not be null.");
                continue;
            }

            if (workflow.Options.MaxAttempts <= 0)
            {
                errors.Add($"Workflows[{i}].Options.MaxAttempts must be greater than 0.");
            }

            if (!IsValidQueueName(workflow.Options.Queue))
            {
                errors.Add($"Workflows[{i}].Options.Queue '{workflow.Options.Queue}' must match '^[a-z][a-z0-9:._-]*$'.");
            }

            if (workflow.Options.Lease <= TimeSpan.Zero)
            {
                errors.Add($"Workflows[{i}].Options.Lease must be greater than zero.");
            }

            if (workflow.Options.Backoff is null)
            {
                errors.Add($"Workflows[{i}].Options.Backoff must not be null.");
            }
            else
            {
                for (int b = 0; b < workflow.Options.Backoff.Count; b++)
                {
                    if (workflow.Options.Backoff[b] < TimeSpan.Zero)
                    {
                        errors.Add($"Workflows[{i}].Options.Backoff[{b}] must not be negative.");
                    }
                }
            }
        }
    }

    private static void ValidateTicks(IList<KernTick> ticks, List<string> errors)
    {
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < ticks.Count; i++)
        {
            KernTick? tick = ticks[i];
            if (tick is null)
            {
                errors.Add($"Ticks[{i}] must not be null.");
                continue;
            }

            if (!IsValidName(tick.Name))
            {
                errors.Add($"Ticks[{i}].Name '{tick.Name}' must match '^[a-z][a-z0-9:._-]*$'.");
            }
            else if (!names.Add(tick.Name))
            {
                errors.Add($"Ticks[{i}].Name '{tick.Name}' is duplicated (names are case-insensitive).");
            }

            if (tick.Every <= TimeSpan.Zero)
            {
                errors.Add($"Ticks[{i}].Every must be greater than zero.");
            }

            if (tick.ExecuteAsync is null)
            {
                errors.Add($"Ticks[{i}].ExecuteAsync must not be null.");
            }
        }
    }
}
