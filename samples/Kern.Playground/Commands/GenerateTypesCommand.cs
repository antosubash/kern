using System.Text;
using Kern.Core;
using Kern.Generators;
using Spectre.Console;

namespace Kern.Playground.Commands;

public sealed class GenerateTypesCommand : IKernCommand
{
    private static readonly UTF8Encoding _utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public string Name => "types:generate";

    public string Description => "Generate TypeScript declarations from [KernProps] types";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        string outputPath = Path.Combine(
            context.App.Environment.ContentRootPath,
            "Resources",
            "js",
            "types",
            "kern.generated.d.ts");

        string? directory = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        await File.WriteAllTextAsync(outputPath, KernGeneratedTypeScriptProps.Content, _utf8NoBom, cancellationToken);

        string permissionsAndSettingsPath = Path.Combine(
            context.App.Environment.ContentRootPath,
            "Resources",
            "js",
            "types",
            "kern.permissions-and-settings.generated.d.ts");
        string permissionsAndSettingsContent = Kern.Generated.KernGeneratedTypeScriptPermissions.Content
            + "\n"
            + Kern.Generated.KernGeneratedTypeScriptSettings.Content;
        await File.WriteAllTextAsync(permissionsAndSettingsPath, permissionsAndSettingsContent, _utf8NoBom, cancellationToken);

        string routesOutputPath = Path.Combine(
            context.App.Environment.ContentRootPath,
            "Resources",
            "js",
            "generated",
            "routes.ts");

        string? routesDir = Path.GetDirectoryName(routesOutputPath);
        if (!string.IsNullOrEmpty(routesDir))
        {
            Directory.CreateDirectory(routesDir);
        }

        await File.WriteAllTextAsync(routesOutputPath, KernGeneratedTypeScriptRoutes.Content, _utf8NoBom, cancellationToken);

        int count = KernGeneratedTypeScriptProps.Interfaces.Count;
        int routeCount = KernGeneratedTypeScriptRoutes.RouteNames.Count;
        string noun = count == 1 ? "interface" : "interfaces";
        string routeNoun = routeCount == 1 ? "route" : "routes";
        string escapedPath = Markup.Escape(outputPath);
        string escapedPermissionsPath = Markup.Escape(permissionsAndSettingsPath);
        string escapedRoutesPath = Markup.Escape(routesOutputPath);

        Panel panel = new(new Markup(
            $"[green]Generated {count} TypeScript {noun} and {routeCount} typed {routeNoun}:[/]\n{escapedPath}\n{escapedPermissionsPath}\n{escapedRoutesPath}"))
        {
            Border = BoxBorder.Rounded,
            BorderStyle = new Style(Color.Green),
            Padding = new Padding(1, 0, 1, 0),
        };

        context.Console.Write(panel);
        return 0;
    }
}
