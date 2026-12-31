using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Kern.Core.Webhooks;

/// <summary>
/// Endpoint metadata indicating that an endpoint verifies incoming webhook signatures
/// using a named scheme. Read by <see cref="KernWebhookBufferingMiddleware"/> before model binding runs.
/// </summary>
public sealed record KernWebhookMetadata(string SchemeName);

/// <summary>
/// Minimal API route builder extensions for attaching <see cref="KernWebhookSignatureEndpointFilter"/>.
/// </summary>
public static class KernWebhookEndpointExtensions
{
    /// <summary>
    /// Verifies incoming webhook HMAC-SHA256 signatures, timestamp tolerance, and replay protection
    /// using the named scheme registered in <see cref="KernWebhookOptions"/>.
    /// </summary>
    public static TBuilder VerifyWebhookSignature<TBuilder>(this TBuilder builder, string scheme)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (!WebhookValidation.IsValidSchemeName(scheme))
        {
            throw new ArgumentException($"Webhook verification scheme name '{scheme}' is invalid.", nameof(scheme));
        }

        return builder
            .WithMetadata(new KernWebhookMetadata(scheme))
            .AddEndpointFilter(new KernWebhookSignatureEndpointFilter(scheme));
    }
}
