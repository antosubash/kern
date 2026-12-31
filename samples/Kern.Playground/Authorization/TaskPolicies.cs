using System.Security.Claims;
using Kern.Playground.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;

namespace Kern.Playground.Authorization;

public static class TaskPolicies
{
    public const string Create = "tasks.create";
    public const string Edit = "tasks.edit";
    public const string Delete = "tasks.delete";

    public static readonly OperationAuthorizationRequirement EditOperation = new() { Name = "Edit" };
    public static readonly OperationAuthorizationRequirement DeleteOperation = new() { Name = "Delete" };
}

/// <summary>
/// Enforces fail-closed owner-only edit/delete authorization on <see cref="TaskItem"/> resources,
/// with an explicit <c>Admin</c> role override (including for unowned tasks).
/// </summary>
public sealed class TaskItemAuthorizationHandler
    : AuthorizationHandler<OperationAuthorizationRequirement, TaskItem>
{
    protected override Task HandleRequirementAsync(
        AuthorizationHandlerContext context,
        OperationAuthorizationRequirement requirement,
        TaskItem resource)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(requirement);

        if (resource is null || context.User.Identity?.IsAuthenticated != true)
        {
            return Task.CompletedTask;
        }

        if (!string.Equals(requirement.Name, TaskPolicies.EditOperation.Name, StringComparison.Ordinal)
            && !string.Equals(requirement.Name, TaskPolicies.DeleteOperation.Name, StringComparison.Ordinal))
        {
            return Task.CompletedTask;
        }

        if (context.User.IsInRole("Admin"))
        {
            context.Succeed(requirement);
            return Task.CompletedTask;
        }

        string? userId = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!string.IsNullOrWhiteSpace(userId)
            && !string.IsNullOrWhiteSpace(resource.OwnerId)
            && string.Equals(userId, resource.OwnerId, StringComparison.Ordinal))
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }
}
