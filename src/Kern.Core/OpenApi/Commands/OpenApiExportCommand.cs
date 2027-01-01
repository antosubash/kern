using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;
using Spectre.Console;

namespace Kern.Core.OpenApi.Commands;

/// <summary>
/// Exports the registered OpenAPI document as deterministic, sorted-key JSON for CI diffing.
/// Rejects unknown flags and arguments strictly (Rule 11).
/// </summary>
public sealed class OpenApiExportCommand : IKernCommand
{
    private static readonly UTF8Encoding _utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public string Name => "openapi:export";

    public string Description => "Export the OpenAPI document as deterministic JSON";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!TryParseArguments(context.Arguments, out string? outputPath, out string? documentName, out bool exportAll, out string? parseError))
        {
            context.Console.MarkupLine($"[red]{Markup.Escape(parseError!)}[/]");
            return 1;
        }

        KernOpenApiOptions? openApiOptions = context.App.Services.GetService<KernOpenApiOptions>();
        OpenApiSpecVersion specVersion = openApiOptions?.SpecVersion ?? OpenApiSpecVersion.OpenApi3_1;

        List<KernOpenApiRegisteredDocument> registeredDocuments =
            [.. context.App.Services.GetServices<KernOpenApiRegisteredDocument>()];

        // WebApplication defers copying mapped DataSources into DI's CompositeEndpointDataSource until routing/endpoints are built.
        EndpointDataSource diDataSource = context.App.Services.GetRequiredService<EndpointDataSource>();
        if (diDataSource.Endpoints.Count == 0)
        {
            context.App.UseRouting();
            ((IApplicationBuilder)context.App).UseEndpoints(static _ => { });
        }

        if (exportAll)
        {
            if (registeredDocuments.Count == 0)
            {
                context.Console.MarkupLine("[red]No OpenAPI documents are registered. Add KernOpenApiPackage in Bootstrap/AppOptions.cs.[/]");
                return 1;
            }

            string outputDirectory = Path.GetFullPath(outputPath!);
            Directory.CreateDirectory(outputDirectory);

            foreach (KernOpenApiRegisteredDocument doc in registeredDocuments)
            {
                IOpenApiDocumentProvider? docProvider = context.App.Services.GetKeyedService<IOpenApiDocumentProvider>(doc.Name);
                if (docProvider is null)
                {
                    context.Console.MarkupLine(
                        $"[red]{Markup.Escape($"OpenAPI document '{doc.Name}' provider could not be resolved.")}[/]");
                    return 1;
                }

                OpenApiDocument openApiDoc = await docProvider.GetOpenApiDocumentAsync(cancellationToken);
                string docJson = OpenApiDeterministicSerializer.Serialize(openApiDoc, specVersion);
                string filePath = Path.Combine(outputDirectory, $"{doc.Name}.json");
                await File.WriteAllTextAsync(filePath, docJson, _utf8NoBom, cancellationToken);
                context.Console.MarkupLine($"[green]{Markup.Escape($"Exported OpenAPI document '{doc.Name}' to '{filePath}'.")}[/]");
            }

            return 0;
        }

        string resolvedName = documentName ?? openApiOptions?.DocumentName ?? KernOpenApiOptions.DefaultDocumentName;
        bool isRegistered = registeredDocuments.Any(d =>
            string.Equals(d.Name, resolvedName, StringComparison.Ordinal));

        if (!isRegistered)
        {
            context.Console.MarkupLine(
                $"[red]{Markup.Escape($"OpenAPI document '{resolvedName}' is not registered. Add KernOpenApiPackage in Bootstrap/AppOptions.cs or specify a registered --document <name>.")}[/]");
            return 1;
        }

        IOpenApiDocumentProvider? provider = context.App.Services.GetKeyedService<IOpenApiDocumentProvider>(resolvedName);
        if (provider is null)
        {
            context.Console.MarkupLine(
                $"[red]{Markup.Escape($"OpenAPI document '{resolvedName}' provider could not be resolved.")}[/]");
            return 1;
        }

        OpenApiDocument document = await provider.GetOpenApiDocumentAsync(cancellationToken);
        string json = OpenApiDeterministicSerializer.Serialize(document, specVersion);

        if (outputPath is not null)
        {
            string fullPath = Path.GetFullPath(outputPath);
            string? directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await File.WriteAllTextAsync(fullPath, json, _utf8NoBom, cancellationToken);
            context.Console.MarkupLine($"[green]{Markup.Escape($"Exported OpenAPI document '{resolvedName}' to '{outputPath}'.")}[/]");
            return 0;
        }

        await context.Console.Profile.Out.Writer.WriteAsync(json.AsMemory(), cancellationToken);
        await context.Console.Profile.Out.Writer.FlushAsync(cancellationToken);
        return 0;
    }

    internal static bool TryParseArguments(
        IReadOnlyList<string> args,
        out string? outputPath,
        out string? documentName,
        out bool exportAll,
        out string? error)
    {
        outputPath = null;
        documentName = null;
        exportAll = false;
        error = null;

        for (int index = 0; index < args.Count; index++)
        {
            string arg = args[index];

            if (string.Equals(arg, "--all", StringComparison.Ordinal))
            {
                if (exportAll)
                {
                    error = "Duplicate option '--all'.";
                    return false;
                }

                exportAll = true;
                continue;
            }

            if (TryMatchOption(args, ref index, arg, "--output", out string? parsedOutput, out string? outputError))
            {
                if (outputError is not null)
                {
                    error = outputError;
                    return false;
                }

                if (outputPath is not null)
                {
                    error = "Duplicate option '--output'.";
                    return false;
                }

                outputPath = parsedOutput;
                continue;
            }

            if (TryMatchOption(args, ref index, arg, "--document", out string? parsedDocument, out string? docError))
            {
                if (docError is not null)
                {
                    error = docError;
                    return false;
                }

                if (documentName is not null)
                {
                    error = "Duplicate option '--document'.";
                    return false;
                }

                documentName = parsedDocument;
                continue;
            }

            error = $"Unknown option or argument '{arg}'. Usage: openapi:export [--output <path>] [--document <name> | --all].";
            return false;
        }

        if (exportAll && documentName is not null)
        {
            error = "Options '--all' and '--document' cannot be used together.";
            return false;
        }

        if (exportAll && string.IsNullOrWhiteSpace(outputPath))
        {
            error = "Option '--all' requires '--output <directory>'.";
            return false;
        }

        return true;
    }

    private static bool TryMatchOption(
        IReadOnlyList<string> args,
        ref int index,
        string current,
        string flagName,
        out string? value,
        out string? error)
    {
        value = null;
        error = null;

        string equalsPrefix = flagName + "=";
        if (current.StartsWith(equalsPrefix, StringComparison.Ordinal))
        {
            string inlineValue = current[equalsPrefix.Length..];
            if (string.IsNullOrWhiteSpace(inlineValue))
            {
                error = $"Option '{flagName}' requires a non-empty value.";
                return true;
            }

            value = inlineValue;
            return true;
        }

        if (!string.Equals(current, flagName, StringComparison.Ordinal))
        {
            return false;
        }

        if (index + 1 >= args.Count)
        {
            error = $"Option '{flagName}' requires a value.";
            return true;
        }

        string next = args[index + 1];
        if (string.IsNullOrWhiteSpace(next) || next.StartsWith("--", StringComparison.Ordinal))
        {
            error = $"Option '{flagName}' requires a non-empty value.";
            return true;
        }

        value = next;
        index++;
        return true;
    }
}
