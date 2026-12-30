using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Verify.Verifiers;

public sealed class AuthRegistrationVerifier : IKernVerifier
{
    public string Feature => "framework";

    public string Name => "framework:auth";

    public string Description => "Verifies authentication scheme and authorization service wiring when auth is installed";

    public VerifyCategory Category => VerifyCategory.Framework;

    public async Task<VerifyOutcome> VerifyAsync(KernVerifyContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        IAuthenticationSchemeProvider? schemeProvider = context.Services.GetService<IAuthenticationSchemeProvider>();
        IAuthorizationService? authorizationService = context.Services.GetService<IAuthorizationService>();

        if (schemeProvider is null && authorizationService is null)
        {
            return VerifyOutcome.Skip("Authentication and authorization services are not registered in this app.");
        }

        if (schemeProvider is null)
        {
            return VerifyOutcome.Fail("IAuthorizationService is registered without IAuthenticationSchemeProvider.");
        }

        if (authorizationService is null)
        {
            return VerifyOutcome.Fail("IAuthenticationSchemeProvider is registered without IAuthorizationService.");
        }

        IEnumerable<AuthenticationScheme> schemes = await schemeProvider.GetAllSchemesAsync();
        string[] schemeNames = [.. schemes.Select(static s => s.Name).Order(StringComparer.Ordinal)];
        AuthenticationScheme? defaultScheme = await schemeProvider.GetDefaultAuthenticateSchemeAsync();

        context.Evidence
            .Add("authSchemes", string.Join(", ", schemeNames))
            .Add("defaultScheme", defaultScheme?.Name ?? "(none)");

        if (schemeNames.Length == 0)
        {
            return VerifyOutcome.Fail("No authentication schemes are registered.");
        }

        return VerifyOutcome.Pass(
            $"Authentication ({schemeNames.Length} scheme(s), default '{defaultScheme?.Name ?? "none"}') and authorization services are wired.");
    }
}
