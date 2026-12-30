using Kern.Core;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Verify.Commands;

public sealed class VerifyCommand : IKernCommand
{
    public string Name => "verify";

    public string Description => "Verify framework wiring, auth/role matrices, and application features";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        bool wantsJson = context.Arguments.Any(static a => string.Equals(a, "--json", StringComparison.Ordinal));

        if (!TryParseArguments(context.Arguments, out ParsedVerifyArgs parsed, out string? error))
        {
            WriteError(context.Console, error!, wantsJson);
            return 2;
        }

        if (parsed.ShowHelp)
        {
            WriteHelp(context.Console);
            return 0;
        }

        KernVerifyRunner? runner = context.App.Services.GetService<KernVerifyRunner>();
        if (runner is null)
        {
            WriteError(
                context.Console,
                "KernVerifyPackage is not installed. Register 'options.Packages.Add(new KernVerifyPackage(...))' in Bootstrap/AppOptions.cs.",
                parsed.JsonOutput);
            return 2;
        }

        VerifyRunOptions runOptions = new()
        {
            Features = parsed.Features,
            Category = parsed.Category,
            BaseUrl = parsed.BaseUrl,
            SkipBrowser = parsed.SkipBrowser,
            RequireBrowser = parsed.RequireBrowser,
        };

        try
        {
            if (parsed.ListOnly)
            {
                IReadOnlyList<IKernVerifier> all = runner.GetVerifiers(context.App.Services);
                IReadOnlyList<IKernVerifier> selected = KernVerifyRunner.SelectVerifiers(all, runOptions);

                if (parsed.JsonOutput)
                {
                    VerifyReportWriter.WriteListJson(context.Console, selected);
                }
                else
                {
                    VerifyReportWriter.WriteListConsole(context.Console, selected);
                }

                return 0;
            }

            VerifyReport report = await runner.RunAsync(
                context.Options,
                runOptions,
                context.App.Services,
                transportOverride: null,
                hostApp: context.App,
                cancellationToken);

            if (parsed.JsonOutput)
            {
                VerifyReportWriter.WriteJson(context.Console, report);
            }
            else
            {
                VerifyReportWriter.WriteConsole(context.Console, report);
            }

            return report.Passed ? 0 : 1;
        }
        catch (VerifyFilterException filterEx)
        {
            WriteError(context.Console, filterEx.Message, parsed.JsonOutput);
            return 2;
        }
    }

    private static bool TryParseArguments(IReadOnlyList<string> args, out ParsedVerifyArgs parsed, out string? error)
    {
        List<string> features = [];
        VerifyCategory? category = null;
        Uri? baseUrl = null;
        bool json = false;
        bool list = false;
        bool noBrowser = false;
        bool requireBrowser = false;
        bool help = false;

        for (int index = 0; index < args.Count; index++)
        {
            string arg = args[index];
            switch (arg)
            {
                case "-h":
                case "--help":
                    help = true;
                    break;

                case "--json":
                    json = true;
                    break;

                case "--list":
                    list = true;
                    break;

                case "--no-browser":
                    noBrowser = true;
                    break;

                case "--require-browser":
                    requireBrowser = true;
                    break;

                case "--feature":
                case "-f":
                    if (index + 1 >= args.Count || string.IsNullOrWhiteSpace(args[index + 1]))
                    {
                        parsed = default;
                        error = $"Option '{arg}' requires a feature name.";
                        return false;
                    }

                    features.Add(args[++index]);
                    break;

                case "--category":
                case "-c":
                    if (index + 1 >= args.Count
                        || int.TryParse(args[index + 1], out _)
                        || !Enum.TryParse(args[index + 1], ignoreCase: true, out VerifyCategory parsedCategory)
                        || !Enum.IsDefined(parsedCategory))
                    {
                        string valid = string.Join(", ", Enum.GetNames<VerifyCategory>());
                        parsed = default;
                        error = $"Option '{arg}' requires a valid category ({valid}).";
                        return false;
                    }

                    category = parsedCategory;
                    index++;
                    break;

                case "--url":
                    if (index + 1 >= args.Count
                        || !Uri.TryCreate(args[index + 1], UriKind.Absolute, out Uri? parsedUri)
                        || (parsedUri.Scheme != Uri.UriSchemeHttp && parsedUri.Scheme != Uri.UriSchemeHttps))
                    {
                        parsed = default;
                        error = "Option '--url' requires a valid absolute http:// or https:// URL.";
                        return false;
                    }

                    baseUrl = parsedUri;
                    index++;
                    break;

                default:
                    parsed = default;
                    error = $"Unknown option '{arg}'. Run 'verify --help' to see supported options.";
                    return false;
            }
        }

        parsed = new ParsedVerifyArgs(features, category, baseUrl, json, list, noBrowser, requireBrowser, help);
        error = null;
        return true;
    }

    private static void WriteHelp(IAnsiConsole console)
    {
        console.MarkupLine("[bold]Usage:[/] verify [options]");
        console.MarkupLine("");
        console.MarkupLine("[bold]Options:[/]");
        console.MarkupLine("  [green]--feature, -f <name>[/]     Filter checks by feature (repeatable)");
        console.MarkupLine("  [green]--category, -c <name>[/]    Filter checks by category (Framework, AuthMatrix, Feature, Http, Browser, Spec)");
        console.MarkupLine("  [green]--url <baseUrl>[/]          Run HTTP/browser checks against an already-running server");
        console.MarkupLine("  [green]--no-browser[/]             Skip browser UI checks");
        console.MarkupLine("  [green]--require-browser[/]        Fail instead of skipping if Playwright Chromium is unavailable");
        console.MarkupLine("  [green]--json[/]                   Emit structured JSON report (schemaVersion: 1)");
        console.MarkupLine("  [green]--list[/]                   List registered verifiers without executing them");
        console.MarkupLine("  [green]-h, --help[/]               Show this help message");
    }

    private static void WriteError(IAnsiConsole console, string message, bool jsonOutput)
    {
        if (jsonOutput)
        {
            string json = System.Text.Json.JsonSerializer.Serialize(new
            {
                schemaVersion = KernVerifyRunner.CurrentSchemaVersion,
                passed = false,
                error = message,
            });
            console.Profile.Out.Writer.WriteLine(json);
            return;
        }

        Panel panel = new(new Markup($"[bold red]{Markup.Escape(message)}[/]"))
        {
            Header = new PanelHeader(" Verify Error "),
            Border = BoxBorder.Rounded,
            BorderStyle = new Style(Color.Red),
            Padding = new Padding(1, 0, 1, 0),
        };
        console.Write(panel);
    }

    private readonly record struct ParsedVerifyArgs(
        IReadOnlyList<string> Features,
        VerifyCategory? Category,
        Uri? BaseUrl,
        bool JsonOutput,
        bool ListOnly,
        bool SkipBrowser,
        bool RequireBrowser,
        bool ShowHelp);
}
