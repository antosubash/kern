# Resource Authorization & Inertia `can` Props

Kern builds resource-based authorization directly on ASP.NET Core's `IAuthorizationService`, `AuthorizationHandler<TRequirement, TResource>`, and `AuthorizationOptions` — with no custom authorization engine (Rules 5 & 8).

## Registering resource policies in `Bootstrap/AppOptions.cs`

Use `AddKernResourcePolicy` inside `ConfigureServices` to register a policy backed either by a scoped `AuthorizationHandler<TRequirement, TResource>` or by an inline predicate over `TResource`. Both overloads call `RequireAuthenticatedUser()` by default so anonymous callers fail closed.

```csharp
using Kern.Core.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;

// Scoped handler (can inject DbContext or other scoped services)
services.AddKernResourcePolicy<OperationAuthorizationRequirement, TaskItemAuthorizationHandler>(
    TaskPolicies.Edit,
    TaskPolicies.EditOperation);

// Or inline predicate
services.AddKernResourcePolicy<TaskItem>(
    TaskPolicies.Edit,
    static (ctx, task) =>
        ctx.User.IsInRole("Admin")
        || string.Equals(ctx.User.FindFirstValue(ClaimTypes.NameIdentifier), task.OwnerId, StringComparison.Ordinal));
```

Handlers check `resource` and `context.User` directly and call `context.Succeed(requirement)` only when access is permitted. If `resource` is `null`, the handler returns without succeeding (fail-closed).

## Startup validation (Rules 10 & 11)

`KernApp.Build` validates authorization policy references after all routes are mapped and before Kestrel binds:

- Every policy name attached to endpoint metadata via `.RequireAuthorization("policy-name")` is validated automatically.
- Policies evaluated only inside handlers or `Inertia.Can(...)` can be registered for startup checking via `options.Authorization.RequirePolicies(...)`:

```csharp
options.Authorization.RequirePolicies(
    TaskPolicies.Create,
    TaskPolicies.Edit,
    TaskPolicies.Delete);
```

All invalid names (blank, whitespace-padded, control characters, over 128 characters) and unregistered policy names are collected and thrown together in a single `KernStartupException`. When a custom `IAuthorizationPolicyProvider` is registered (other than `DefaultAuthorizationPolicyProvider`), dynamic policy names are not rejected against `AuthorizationOptions`.

## Enforcing policies on endpoints

Load the resource, return `404` when absent, evaluate `IAuthorizationService.AuthorizeAsync`, and return `Results.Forbid()` when denied:

```csharp
TaskItem? existing = await repository.GetByIdAsync(id, cancellationToken);
if (existing is null)
{
    return Results.NotFound();
}

AuthorizationResult authResult = await authorizationService.AuthorizeAsync(
    httpContext.User,
    existing,
    TaskPolicies.Edit);
if (!authResult.Succeeded)
{
    return Results.Forbid();
}
```

Keep internal identifiers such as `OwnerId` out of serialized JSON responses (for example with `[property: JsonIgnore]`) and never include policy names or owner details in `403` responses, logs, or traces (Rule 14).

## Sharing `can` capability flags with Inertia

Use `Inertia.Can(...)` to evaluate policies via `IAuthorizationService` and emit only boolean flags (never policy names):

```csharp
// Single policy flag (optional resource or per-request resource factory)
["canCreate"] = Inertia.Can(TaskPolicies.Create),
["canEdit"] = Inertia.Can(TaskPolicies.Edit, task),

// Capability map -> { create: true, edit: false, delete: false }
["can"] = Inertia.Can(new Dictionary<string, string>(StringComparer.Ordinal)
{
    ["create"] = TaskPolicies.Create,
}),

["rowCan"] = Inertia.Can(task, new Dictionary<string, string>(StringComparer.Ordinal)
{
    ["edit"] = TaskPolicies.Edit,
    ["delete"] = TaskPolicies.Delete,
}),
```

Resource-factory overloads (`Inertia.Can(policy, ctx => ...)` and `Inertia.Can(ctx => ..., policies)`) fail closed (returning `false` or all flags `false`) when the factory returns `null`.

### Strict TypeScript types via `Kern.Generators`

Annotate string-to-bool dictionary properties on `[KernProps]` types with `[KernCan(...)]` so `Kern.Generators` emits a closed TypeScript object type instead of an open index signature (zero `any`):

```csharp
[KernProps]
public sealed record TasksPageProps(
    ...,
    [property: KernCan("create")] IReadOnlyDictionary<string, bool> Can,
    IReadOnlyDictionary<string, TaskCapabilities> TaskCan);
```

This generates:

```ts
export interface TasksPageProps {
  readonly can: { readonly create: boolean; };
  readonly taskCan: Readonly<Record<string, TaskCapabilities>>;
}
```

Invalid `[KernCan]` declarations (empty actions, duplicates, blank/control-char keys, or non-`Dictionary<string, bool>` property types) fail compilation with diagnostic `KERN002`.

## Verifying with `Kern.Verify` Auth Matrix

Extend `verify.ConfigureAuthMatrix(...)` with `AddResourcePolicy(...)` to declare explicit `persona × resource × action` expectations:

```csharp
matrix.AddResourcePolicy(
    resource: "task:owned-by-member",
    action: "edit",
    policy: TaskPolicies.Edit,
    resourceFactory: static (_, _) => Task.FromResult<object?>(
        new TaskItem(1, "Owned task", string.Empty, false, DateTimeOffset.UnixEpoch, "verify-member")),
    expectations: static expect =>
    {
        expect[VerifyPersona.AnonymousName] = false;
        expect["member"] = true;
        expect["other-member"] = false;
        expect["admin"] = true;
    });
```

Every configured persona (including `anonymous`) must have an explicit `true`/`false` expectation. Missing expectations, `null` resources, unknown persona names, and unexpected allow/deny decisions fail loudly.

## Reference implementation

See `samples/Kern.Playground`:

- `Authorization/TaskPolicies.cs` (`TaskPolicies`, `TaskItemAuthorizationHandler`)
- `Bootstrap/AppOptions.cs` (registration and `options.Authorization.RequirePolicies`)
- `Routes/TaskRoutes.cs` (`PATCH` and `DELETE /api/tasks/{id:int}`)
- `Handlers/Tasks/TasksHandler.cs` (`Inertia.Can` and per-task `taskCan` props)
- `Verify/PlaygroundVerifiers.cs` (endpoint and resource Auth Matrix rules)
