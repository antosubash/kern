using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Verify.Verifiers;

/// <summary>
/// Evaluates fail-closed persona × resource × action authorization expectations directly against
/// ASP.NET Core's <see cref="IAuthorizationService"/> inside an isolated DI scope per cell.
/// </summary>
internal static class ResourceAuthMatrixEvaluator
{
    public static async Task<List<VerifyAuthMatrixCellResult>> EvaluateAsync(
        KernVerifyContext context,
        KernAuthMatrixOptions matrix,
        IReadOnlyList<VerifyPersona> personas,
        CancellationToken cancellationToken)
    {
        List<VerifyAuthMatrixCellResult> cells = [];
        if (matrix.ResourceRules.Count == 0)
        {
            return cells;
        }

        string defaultScheme = await ResolveDefaultSchemeAsync(context.Services, matrix);

        foreach (ResourceAuthMatrixRule rule in matrix.ResourceRules)
        {
            string pattern = $"{rule.Resource} [{rule.Action}]";
            string target = $"policy:{rule.Policy}";

            if (rule.ResourceFactory is null)
            {
                cells.Add(new VerifyAuthMatrixCellResult(
                    "POLICY",
                    pattern,
                    target,
                    "resource",
                    "non-null resource",
                    null,
                    false,
                    $"Resource rule '{pattern}' has no ResourceFactory configured."));
                continue;
            }

            foreach (VerifyPersona persona in personas)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!rule.PersonaExpectations.TryGetValue(persona.Name, out bool expectedAllowed))
                {
                    cells.Add(new VerifyAuthMatrixCellResult(
                        "POLICY",
                        pattern,
                        target,
                        persona.Name,
                        "explicit expectation",
                        null,
                        false,
                        $"Missing explicit expectation for persona '{persona.Name}' on resource '{rule.Resource}' action '{rule.Action}'."));
                    continue;
                }

                VerifyAuthMatrixCellResult cell = await EvaluateSingleCellAsync(
                    context.Services,
                    rule,
                    pattern,
                    target,
                    persona,
                    defaultScheme,
                    expectedAllowed,
                    cancellationToken);
                cells.Add(cell);
            }
        }

        return cells;
    }

    private static async Task<VerifyAuthMatrixCellResult> EvaluateSingleCellAsync(
        IServiceProvider rootServices,
        ResourceAuthMatrixRule rule,
        string pattern,
        string target,
        VerifyPersona persona,
        string defaultScheme,
        bool expectedAllowed,
        CancellationToken cancellationToken)
    {
        string expectedLabel = expectedAllowed ? "allow" : "deny";

        await using AsyncServiceScope scope = rootServices.CreateAsyncScope();
        IAuthorizationService? authorizationService = scope.ServiceProvider.GetService<IAuthorizationService>();
        if (authorizationService is null)
        {
            return new VerifyAuthMatrixCellResult(
                "POLICY",
                pattern,
                target,
                persona.Name,
                expectedLabel,
                null,
                false,
                "IAuthorizationService is not registered in the application.");
        }

        object? resource;
        try
        {
            resource = await rule.ResourceFactory!(scope.ServiceProvider, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Isolate per-cell factory failures into failed matrix cells so remaining rules still verify.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            return new VerifyAuthMatrixCellResult(
                "POLICY",
                pattern,
                target,
                persona.Name,
                expectedLabel,
                null,
                false,
                $"ResourceFactory threw {ex.GetType().Name}: {VerifySecretRedactor.RedactText(ex.Message)}");
        }

        if (resource is null)
        {
            return new VerifyAuthMatrixCellResult(
                "POLICY",
                pattern,
                target,
                persona.Name,
                expectedLabel,
                null,
                false,
                $"ResourceFactory returned null for resource '{rule.Resource}' action '{rule.Action}'.");
        }

        ClaimsPrincipal principal = persona.BuildPrincipal(defaultScheme);

        AuthorizationResult result;
        try
        {
            result = await authorizationService.AuthorizeAsync(principal, resource, rule.Policy);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Isolate policy evaluation failures (such as unregistered policies) into failed matrix cells.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            return new VerifyAuthMatrixCellResult(
                "POLICY",
                pattern,
                target,
                persona.Name,
                expectedLabel,
                null,
                false,
                $"Authorization policy '{rule.Policy}' threw {ex.GetType().Name}: {VerifySecretRedactor.RedactText(ex.Message)}");
        }

        bool actualAllowed = result.Succeeded;
        bool passed = actualAllowed == expectedAllowed;
        int actualStatus = actualAllowed ? StatusCodes.Status200OK : StatusCodes.Status403Forbidden;
        string actualVerb = actualAllowed ? "allowed" : "denied";
        string expectedVerb = expectedAllowed ? "allowed" : "denied";

        return new VerifyAuthMatrixCellResult(
            "POLICY",
            pattern,
            target,
            persona.Name,
            expectedLabel,
            actualStatus,
            passed,
            passed
                ? $"Persona '{persona.Name}' was {actualVerb} as expected on '{pattern}'."
                : $"Expected persona '{persona.Name}' to be {expectedVerb} on '{pattern}', but policy '{rule.Policy}' {actualVerb} access.");
    }

    private static async Task<string> ResolveDefaultSchemeAsync(
        IServiceProvider services,
        KernAuthMatrixOptions matrix)
    {
        if (!string.IsNullOrWhiteSpace(matrix.DefaultAuthenticationScheme))
        {
            return matrix.DefaultAuthenticationScheme;
        }

        IAuthenticationSchemeProvider? schemeProvider = services.GetService<IAuthenticationSchemeProvider>();
        if (schemeProvider is not null)
        {
            AuthenticationScheme? defaultScheme = await schemeProvider.GetDefaultAuthenticateSchemeAsync()
                ?? await schemeProvider.GetDefaultSignInSchemeAsync();
            if (!string.IsNullOrWhiteSpace(defaultScheme?.Name))
            {
                return defaultScheme.Name;
            }
        }

        return "Kern.Verify";
    }
}
