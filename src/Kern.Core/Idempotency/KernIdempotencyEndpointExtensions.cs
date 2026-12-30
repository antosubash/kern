using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Kern.Core.Idempotency;

/// <summary>
/// Endpoint metadata indicating that an endpoint opts into HTTP <c>Idempotency-Key</c> handling.
/// Read by <see cref="KernIdempotencyBufferingMiddleware"/> before model binding runs.
/// </summary>
public sealed record KernIdempotencyMetadata(bool? RequiredOverride = null);

/// <summary>
/// Minimal API route builder extensions for attaching <see cref="KernIdempotencyEndpointFilter"/>.
/// </summary>
public static class KernIdempotencyEndpointExtensions
{
    /// <summary>
    /// Enables <c>Idempotency-Key</c> deduplication and replay on an unsafe HTTP endpoint or route group.
    /// Uses <see cref="KernIdempotencyOptions.RequiredByDefault"/> (default <c>false</c>) to decide whether
    /// requests omitting the header are allowed through.
    /// </summary>
    public static TBuilder RequireIdempotency<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder
            .WithMetadata(new KernIdempotencyMetadata())
            .AddEndpointFilter(new KernIdempotencyEndpointFilter());
    }

    /// <summary>
    /// Enables <c>Idempotency-Key</c> deduplication and replay on an unsafe HTTP endpoint or route group
    /// with an explicit requirement override.
    /// </summary>
    public static TBuilder RequireIdempotency<TBuilder>(this TBuilder builder, bool required)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder
            .WithMetadata(new KernIdempotencyMetadata(required))
            .AddEndpointFilter(new KernIdempotencyEndpointFilter(required));
    }
}
