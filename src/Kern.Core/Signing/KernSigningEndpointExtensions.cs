using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Core.Signing;

/// <summary>
/// Minimal API endpoint filter extensions for enforcing valid signed URLs.
/// </summary>
public static class KernSigningEndpointExtensions
{
    public const string InvalidSignatureProblemType = "https://kern.dev/problems/invalid-signature";

    /// <summary>
    /// Rejects requests whose URL signature is missing, invalid, expired, or (when <paramref name="singleUse"/> is <c>true</c>) already consumed.
    /// Returns a redacted RFC 7807 <c>403 Forbidden</c> problem response (Rule 14).
    /// </summary>
    public static RouteHandlerBuilder RequireValidSignature(
        this RouteHandlerBuilder builder,
        bool singleUse = false,
        bool ignoreHttpMethod = false)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddEndpointFilter(new KernSignatureEndpointFilter(singleUse, ignoreHttpMethod));
    }

    /// <summary>
    /// Rejects requests to any route in this group whose URL signature is missing, invalid, expired, or already consumed.
    /// </summary>
    public static RouteGroupBuilder RequireValidSignature(
        this RouteGroupBuilder builder,
        bool singleUse = false,
        bool ignoreHttpMethod = false)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddEndpointFilter(new KernSignatureEndpointFilter(singleUse, ignoreHttpMethod));
    }

    private sealed class KernSignatureEndpointFilter(bool singleUse, bool ignoreHttpMethod) : IEndpointFilter
    {
        public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
        {
            IKernUrlSigner? signer = context.HttpContext.RequestServices.GetService<IKernUrlSigner>();
            if (signer is null)
            {
                throw new InvalidOperationException(
                    "RequireValidSignature() requires IKernUrlSigner. Register KernSigningPackage or call services.AddKernSigning().");
            }

            SignedUrlVerificationResult result = await signer.VerifyAndConsumeRequestAsync(
                context.HttpContext.Request,
                singleUse,
                ignoreHttpMethod,
                context.HttpContext.RequestAborted);

            if (!result.IsValid)
            {
                return Results.Problem(
                    title: "Invalid or expired signature",
                    detail: "The signed URL is missing, invalid, expired, or has already been used.",
                    statusCode: StatusCodes.Status403Forbidden,
                    type: InvalidSignatureProblemType);
            }

            return await next(context);
        }
    }
}
