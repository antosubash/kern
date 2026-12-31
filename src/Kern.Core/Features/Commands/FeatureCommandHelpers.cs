using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Core.Features.Commands;

internal static class FeatureCommandHelpers
{
    public static bool TryResolveServices(
        KernCommandContext context,
        string commandName,
        out IFeatureFlagStore store,
        out KernFeatureFlagsOptions options,
        out KernFeatureDefinitionProvider? provider)
    {
        store = context.App.Services.GetService<IFeatureFlagStore>()!;
        options = context.App.Services.GetService<KernFeatureFlagsOptions>()!;
        provider = context.App.Services.GetService<KernFeatureDefinitionProvider>();

        if (store is not null && options is not null)
        {
            return true;
        }

        Panel warning = new Panel("[yellow]Kern feature flags are not registered in this application.[/]")
            .Border(BoxBorder.Rounded)
            .BorderColor(Color.Yellow)
            .Header(Markup.Escape(commandName));

        context.Console.Write(warning);
        return false;
    }

    public static bool TryValidateDeclaredFlag(
        string flagName,
        KernFeatureFlagsOptions options,
        out string? error)
    {
        if (!KernFeatureFlagValidation.TryValidateName(flagName, out error))
        {
            return false;
        }

        if (!options.IsDeclared(flagName))
        {
            error = $"Unknown feature flag '{flagName}'. Declare it in KernFeatureFlagsOptions.DeclareFlag(...).";
            return false;
        }

        error = null;
        return true;
    }
}
