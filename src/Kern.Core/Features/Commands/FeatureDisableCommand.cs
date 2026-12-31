using Spectre.Console;

namespace Kern.Core.Features.Commands;

/// <summary>
/// Disables a declared feature flag while preserving its stored targeting configuration.
/// </summary>
public sealed class FeatureDisableCommand : IKernCommand
{
    public string Name => "feature:disable";

    public string Description => "Disable a declared feature flag";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!TryParseArguments(context.Arguments, out string? flagName, out string? error))
        {
            context.Console.MarkupLine($"[red]{Markup.Escape(error!)}[/]");
            return 1;
        }

        if (!FeatureCommandHelpers.TryResolveServices(context, Name, out IFeatureFlagStore store, out KernFeatureFlagsOptions options, out KernFeatureDefinitionProvider? provider))
        {
            return 1;
        }

        if (!FeatureCommandHelpers.TryValidateDeclaredFlag(flagName!, options, out error))
        {
            context.Console.MarkupLine($"[red]{Markup.Escape(error!)}[/]");
            return 1;
        }

        await store.EnsureSchemaAsync(cancellationToken);
        FeatureFlagDefinition? existing = await store.GetAsync(flagName!, cancellationToken);
        DeclaredFeatureFlag declared = options.DeclaredFlags[flagName!];

        FeatureFlagDefinition updated = (existing ?? FeatureFlagDefinition.FromDeclared(declared, context.TimeProvider.GetUtcNow())) with
        {
            Enabled = false,
            UpdatedAt = context.TimeProvider.GetUtcNow(),
        };

        await store.SetAsync(updated, cancellationToken);
        if (provider is not null)
        {
            await provider.InvalidateAsync(flagName!, cancellationToken);
        }

        context.Console.MarkupLine(
            $"[green]{Markup.Escape($"Disabled feature flag '{flagName}'.")}[/]");
        return 0;
    }

    private static bool TryParseArguments(
        IReadOnlyList<string> args,
        out string? flagName,
        out string? error)
    {
        flagName = null;
        error = null;

        foreach (string arg in args)
        {
            if (arg.StartsWith('-', StringComparison.Ordinal))
            {
                error = $"Unknown option '{arg}'. Usage: feature:disable <flag>.";
                return false;
            }

            if (flagName is not null)
            {
                error = "Too many arguments. Usage: feature:disable <flag>.";
                return false;
            }

            flagName = arg;
        }

        if (flagName is null)
        {
            error = "Missing feature flag name. Usage: feature:disable <flag>.";
            return false;
        }

        return KernFeatureFlagValidation.TryValidateName(flagName, out error);
    }
}
