using Kern.Core.Health;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.LoadTest;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        LoadTestParseResult parseResult = LoadTestOptions.Parse(args);
        if (!parseResult.IsValid || parseResult.Options is null)
        {
            foreach (string error in parseResult.Errors)
            {
                await Console.Error.WriteLineAsync($"ERROR: {KernDoctorRedactor.Redact(error)}");
            }

            await Console.Error.WriteLineAsync();
            await Console.Error.WriteLineAsync(LoadTestOptions.Usage);
            return 1;
        }

        LoadTestOptions options = parseResult.Options;
        using CancellationTokenSource cts = new();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cts.Cancel();
        };

        try
        {
            LoadTestReport report = await ExecuteAsync(options, TimeProvider.System, cts.Token);
            LoadTestReportWriter.WriteConsoleTable(AnsiConsole.Console, report);
            await LoadTestReportWriter.WriteOutputsAsync(report, options.MarkdownOutPath, options.JsonOutPath, cts.Token);
            return report.Passed ? 0 : 1;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            await Console.Error.WriteLineAsync("Load test cancelled.");
            return 130;
        }
#pragma warning disable CA1031 // Top-level CLI error boundary redacts secrets before writing to stderr (Rule 14).
        catch (Exception ex)
#pragma warning restore CA1031
        {
            await Console.Error.WriteLineAsync($"ERROR: {KernDoctorRedactor.Redact(ex.Message, maxLength: 500)}");
            return 1;
        }
    }

    public static async Task<LoadTestReport> ExecuteAsync(
        LoadTestOptions options,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);

        await using ServiceProvider services = new ServiceCollection()
            .AddHttpClient("kern-loadtest", static client =>
            {
                client.Timeout = TimeSpan.FromSeconds(30);
            })
            .ConfigurePrimaryHttpMessageHandler(static () => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                MaxConnectionsPerServer = 256,
            })
            .Services
            .BuildServiceProvider();

        IHttpClientFactory httpClientFactory = services.GetRequiredService<IHttpClientFactory>();
        using HttpClient httpClient = httpClientFactory.CreateClient("kern-loadtest");

        if (options.IsExternalCluster)
        {
            return await LoadTestScenarios.RunAllAsync(
                options,
                options.WebUrls,
                selfHostedCluster: null,
                httpClient,
                timeProvider,
                cancellationToken);
        }

        await using LoadTestClusterHost cluster = await LoadTestClusterHost.StartAsync(
            options.DatabaseConnectionString!,
            options.RedisConnectionString!,
            httpClient,
            cancellationToken);

        return await LoadTestScenarios.RunAllAsync(
            options,
            cluster.WebUrls,
            cluster,
            httpClient,
            timeProvider,
            cancellationToken);
    }
}
