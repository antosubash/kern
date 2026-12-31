using Kern.Core.UI;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace Kern.Data.Conventions;

/// <summary>
/// Minimal API endpoint filter extensions that translate EF Core <see cref="DbUpdateConcurrencyException"/>
/// into standardized Rule 16 <see cref="KernConflictProblem"/> (<c>409 Conflict</c>) responses without leaking
/// SQL, connection strings, or entity column values (Rule 14).
/// </summary>
public static class KernConcurrencyEndpointExtensions
{
    public static RouteHandlerBuilder HandleConcurrencyConflicts(
        this RouteHandlerBuilder builder,
        string? resource = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddEndpointFilter(new KernConcurrencyEndpointFilter(resource));
    }

    public static RouteGroupBuilder HandleConcurrencyConflicts(
        this RouteGroupBuilder builder,
        string? resource = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddEndpointFilter(new KernConcurrencyEndpointFilter(resource));
    }

    private sealed class KernConcurrencyEndpointFilter(string? resource) : IEndpointFilter
    {
        public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
        {
            try
            {
                return await next(context);
            }
            catch (DbUpdateConcurrencyException)
            {
                return KernConflictProblem.Create(
                    detail: "The resource was modified by another request. Reload the latest version and try again.",
                    instance: context.HttpContext.Request.Path.Value,
                    resource: resource);
            }
        }
    }
}
