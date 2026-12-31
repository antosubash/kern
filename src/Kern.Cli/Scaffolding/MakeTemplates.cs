namespace Kern.Cli.Scaffolding;

internal static class MakeTemplates
{
    public static (IReadOnlyDictionary<string, string> Files, string Snippet) BuildHandler(
        string name,
        string slug,
        string rootNamespace,
        bool hasKernVerify)
    {
        string handlerPath = $"Handlers/{name}/{name}Handler.cs";
        string verifierPath = $"Verify/{name}Verifier.cs";

        string handlerContent = $$"""
            using Microsoft.AspNetCore.Http;

            namespace {{rootNamespace}}.Handlers.{{name}};

            /// <summary>
            /// Resource endpoint handlers for {{name}}.
            /// </summary>
            public static class {{name}}Handler
            {
                public static IResult List() =>
                    Results.Ok(new { resource = "{{slug}}", items = Array.Empty<object>() });

                public static IResult Show(string id) =>
                    Results.Ok(new { resource = "{{slug}}", id });
            }

            """;

        string verifierContent = hasKernVerify
            ? $$"""
                using System.Net;
                using Kern.Verify;

                namespace {{rootNamespace}}.Verify;

                /// <summary>
                /// Verification check for <c>{{name}}Handler</c>.
                /// </summary>
                public sealed class {{name}}Verifier : IKernVerifier
                {
                    public string Feature => "{{slug}}";

                    public string Name => "{{slug}}:list";

                    public string Description => "Verifies GET /api/{{slug}} returns HTTP 200";

                    public VerifyCategory Category => VerifyCategory.Feature;

                    public async Task<VerifyOutcome> VerifyAsync(KernVerifyContext context, CancellationToken cancellationToken)
                    {
                        ArgumentNullException.ThrowIfNull(context);

                        using HttpResponseMessage response = await context.Http.GetAsync(
                            new Uri("/api/{{slug}}", UriKind.Relative),
                            cancellationToken);
                        context.Evidence.Add("statusCode", (int)response.StatusCode);

                        return response.StatusCode == HttpStatusCode.OK
                            ? VerifyOutcome.Pass("GET /api/{{slug}} returned HTTP 200.")
                            : VerifyOutcome.Fail($"GET /api/{{slug}} returned {(int)response.StatusCode} instead of 200.");
                    }
                }

                """
            : $$"""
                using System.Net;

                namespace {{rootNamespace}}.Verify;

                /// <summary>
                /// Verification stub for <c>{{name}}Handler</c>.
                /// Add a <c>Kern.Verify</c> reference and implement <c>IKernVerifier</c> to run this check via <c>kern verify</c>.
                /// </summary>
                public static class {{name}}Verifier
                {
                    public const string RoutePath = "/api/{{slug}}";

                    public static async Task<bool> CheckAsync(HttpClient httpClient, CancellationToken cancellationToken = default)
                    {
                        ArgumentNullException.ThrowIfNull(httpClient);

                        using HttpResponseMessage response = await httpClient.GetAsync(
                            new Uri(RoutePath, UriKind.Relative),
                            cancellationToken);
                        return response.StatusCode == HttpStatusCode.OK;
                    }
                }

                """;

        string snippet = $$"""
            // In Routes/ApiRoutes.cs:
            using {{rootNamespace}}.Handlers.{{name}};

            endpoints.MapGet("/{{slug}}", {{name}}Handler.List)
                .WithName("api.{{slug}}.list");
            endpoints.MapGet("/{{slug}}/{id}", {{name}}Handler.Show)
                .WithName("api.{{slug}}.show");
            """;

        Dictionary<string, string> files = new(StringComparer.Ordinal)
        {
            [handlerPath] = handlerContent,
            [verifierPath] = verifierContent,
        };

        return (files, snippet);
    }

    public static (IReadOnlyDictionary<string, string> Files, string Snippet) BuildJob(
        string name,
        string slug,
        string rootNamespace)
    {
        string jobPath = $"Jobs/{name}Job.cs";

        string content = $$"""
            using Kern.Jobs;
            using Microsoft.Extensions.Logging;

            namespace {{rootNamespace}}.Jobs;

            /// <summary>
            /// Durable background job payload for {{name}}.
            /// </summary>
            public sealed record {{name}}Job(string Payload) : IKernJob;

            public sealed partial class {{name}}JobHandler : IKernJobHandler<{{name}}Job>
            {
                private readonly ILogger<{{name}}JobHandler> _logger;

                public {{name}}JobHandler(ILogger<{{name}}JobHandler> logger)
                {
                    ArgumentNullException.ThrowIfNull(logger);
                    _logger = logger;
                }

                public Task HandleAsync({{name}}Job job, CancellationToken cancellationToken)
                {
                    ArgumentNullException.ThrowIfNull(job);
                    cancellationToken.ThrowIfCancellationRequested();

                    LogHandled(_logger, job.Payload);
                    return Task.CompletedTask;
                }

                [LoggerMessage(Level = LogLevel.Information, Message = "Handled {{name}}Job ({Payload}).")]
                private static partial void LogHandled(ILogger logger, string payload);
            }

            """;

        string snippet = $$"""
            // In Bootstrap/AppOptions.cs inside KernJobsPackage:
            using {{rootNamespace}}.Jobs;

            jobs.RegisterJob<{{name}}Job, {{name}}JobHandler>(name: "app.{{slug}}");
            """;

        return (new Dictionary<string, string>(StringComparer.Ordinal) { [jobPath] = content }, snippet);
    }

    public static (IReadOnlyDictionary<string, string> Files, string Snippet) BuildWorkflow(
        string name,
        string slug,
        string rootNamespace)
    {
        string workflowPath = $"Workflows/{name}Workflow.cs";

        string content = $$"""
            using Kern.Jobs.Workflows;
            using Microsoft.Extensions.Logging;

            namespace {{rootNamespace}}.Workflows;

            /// <summary>
            /// Replay-journaled durable workflow definition for {{name}}.
            /// </summary>
            public sealed record {{name}}Workflow(string Subject) : IKernWorkflow;

            public sealed partial class {{name}}WorkflowHandler : IKernWorkflowHandler<{{name}}Workflow>
            {
                private readonly ILogger<{{name}}WorkflowHandler> _logger;

                public {{name}}WorkflowHandler(ILogger<{{name}}WorkflowHandler> logger)
                {
                    ArgumentNullException.ThrowIfNull(logger);
                    _logger = logger;
                }

                public async Task ExecuteAsync(
                    WorkflowRun run,
                    {{name}}Workflow workflow,
                    CancellationToken cancellationToken)
                {
                    ArgumentNullException.ThrowIfNull(run);
                    ArgumentNullException.ThrowIfNull(workflow);

                    string subject = await run.StepAsync(
                        "start",
                        ct =>
                        {
                            ct.ThrowIfCancellationRequested();
                            return Task.FromResult(workflow.Subject);
                        },
                        cancellationToken);

                    LogCompleted(_logger, subject);
                }

                [LoggerMessage(Level = LogLevel.Information, Message = "Completed {{name}}Workflow for {Subject}.")]
                private static partial void LogCompleted(ILogger logger, string subject);
            }

            """;

        string snippet = $$"""
            // In Bootstrap/AppOptions.cs inside KernJobsPackage:
            using {{rootNamespace}}.Workflows;

            jobs.RegisterWorkflow<{{name}}Workflow, {{name}}WorkflowHandler>(name: "app.{{slug}}");
            """;

        return (new Dictionary<string, string>(StringComparer.Ordinal) { [workflowPath] = content }, snippet);
    }

    public static (IReadOnlyDictionary<string, string> Files, string Snippet) BuildPackage(
        string name,
        string rootNamespace)
    {
        string optionsPath = $"Packages/{name}Options.cs";
        string validatorPath = $"Packages/{name}Validator.cs";
        string packagePath = $"Packages/{name}Package.cs";

        string optionsContent = $$"""
            namespace {{rootNamespace}}.Packages;

            /// <summary>
            /// Configuration options for <see cref="{{name}}Package"/>.
            /// </summary>
            public sealed class {{name}}Options
            {
                public bool Enabled { get; set; } = true;
            }

            """;

        string validatorContent = $$"""
            namespace {{rootNamespace}}.Packages;

            /// <summary>
            /// Startup validator for <see cref="{{name}}Options"/>.
            /// </summary>
            public static class {{name}}Validator
            {
                public static IReadOnlyList<string> CollectErrors({{name}}Options options)
                {
                    ArgumentNullException.ThrowIfNull(options);

                    // Add startup validation checks here so all wiring errors are reported together.
                    List<string> errors = [];
                    return errors;
                }
            }

            """;

        string packageContent = $$"""
            using Kern.Core;

            namespace {{rootNamespace}}.Packages;

            /// <summary>
            /// Self-contained <see cref="IKernPackage"/> for {{name}}.
            /// </summary>
            public sealed class {{name}}Package : IKernPackage
            {
                private readonly Action<{{name}}Options>? _configure;

                public {{name}}Package(Action<{{name}}Options>? configure = null)
                {
                    _configure = configure;
                }

                public void Register(KernPackageRegistrar app)
                {
                    ArgumentNullException.ThrowIfNull(app);

                    app.OnAfterRegister(registrar =>
                    {
                        {{name}}Options options = new();
                        _configure?.Invoke(options);

                        foreach (string error in {{name}}Validator.CollectErrors(options))
                        {
                            registrar.AddProblem(error);
                        }
                    });
                }
            }

            """;

        string snippet = $$"""
            // In Bootstrap/AppOptions.cs:
            using {{rootNamespace}}.Packages;

            options.Packages.Add(new {{name}}Package());
            """;

        Dictionary<string, string> files = new(StringComparer.Ordinal)
        {
            [optionsPath] = optionsContent,
            [validatorPath] = validatorContent,
            [packagePath] = packageContent,
        };

        return (files, snippet);
    }

    public static (IReadOnlyDictionary<string, string> Files, string Snippet) BuildSeeder(
        string name,
        string slug,
        string rootNamespace)
    {
        string className = name.EndsWith("Seeder", StringComparison.Ordinal) ? name : $"{name}Seeder";
        string seederPath = $"Data/Seeders/{className}.cs";
        string content = $$"""
            using Kern.Data.Seeding;

            namespace {{rootNamespace}}.Data.Seeders;

            /// <summary>
            /// Idempotent database seeder (<c>db:seed --seeder app.{{slug}}</c>).
            /// </summary>
            public sealed class {{className}} : IKernSeeder
            {
                public string Name => "app.{{slug}}";

                public int Order => 10;

                public bool AllowInProduction => false;

                public Task SeedAsync(CancellationToken cancellationToken = default)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // Add idempotent seed logic here (check before inserting so repeated runs are safe).
                    return Task.CompletedTask;
                }
            }

            """;

        string snippet = $$"""
            // In Bootstrap/AppOptions.cs:
            using {{rootNamespace}}.Data.Seeders;

            options.Packages.Add(new KernSeedingPackage(static seeders =>
            {
                seeders.AddSeeder<{{className}}>();
            }));
            """;

        return (new Dictionary<string, string>(StringComparer.Ordinal) { [seederPath] = content }, snippet);
    }

    public static (IReadOnlyDictionary<string, string> Files, string Snippet) BuildEvent(
        string name,
        string rootNamespace)
    {
        string className = name.EndsWith("Event", StringComparison.Ordinal) ? name : $"{name}Event";
        string eventPath = Path.Combine("Events", $"{className}.cs");

        string content = $$"""
            using Kern.Core.Events;

            namespace {{rootNamespace}}.Events;

            public sealed record {{className}}(Guid EntityId) : IKernEvent;

            """;

        string snippet = $$"""
            // Dispatch from any handler or service:
            using {{rootNamespace}}.Events;

            await eventDispatcher.DispatchAsync(new {{className}}(entity.Id), cancellationToken);
            """;

        return (new Dictionary<string, string>(StringComparer.Ordinal) { [eventPath] = content }, snippet);
    }

    public static (IReadOnlyDictionary<string, string> Files, string Snippet) BuildListener(
        string name,
        string rootNamespace)
    {
        string className = name.EndsWith("Listener", StringComparison.Ordinal) ? name : $"{name}Listener";
        string baseName = name.EndsWith("Listener", StringComparison.Ordinal) && name.Length > "Listener".Length
            ? name[..^"Listener".Length]
            : name;
        string eventName = $"{baseName}Event";
        string listenerPath = Path.Combine("Listeners", $"{className}.cs");

        string content = $$"""
            using Kern.Core.Events;
            using {{rootNamespace}}.Events;

            namespace {{rootNamespace}}.Listeners;

            public sealed class {{className}} : IKernEventListener<{{eventName}}>
            {
                public Task HandleAsync({{eventName}} @event, CancellationToken cancellationToken)
                {
                    ArgumentNullException.ThrowIfNull(@event);
                    cancellationToken.ThrowIfCancellationRequested();
                    return Task.CompletedTask;
                }
            }

            """;

        string snippet = $$"""
            // In Bootstrap/AppOptions.cs:
            using Kern.Core.Events;
            using {{rootNamespace}}.Events;
            using {{rootNamespace}}.Listeners;

            options.Packages.Add(new KernEventsPackage(static events =>
            {
                events.Listen<{{eventName}}, {{className}}>();
            }));
            """;

        return (new Dictionary<string, string>(StringComparer.Ordinal) { [listenerPath] = content }, snippet);
    }
}
