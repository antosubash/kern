using System.Security.Claims;
using Kern.Core;
using Kern.Core.Permissions;
using Kern.Core.Settings;
using Kern.Core.UI;
using Kern.Playground.Authorization;
using Kern.Playground.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Kern.Playground.Routes;

public static class SettingsRoutes
{
    public static void Map(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);

        routes.MapGet(
            "/settings/public",
            static async (
                ClaimsPrincipal user,
                IKernSettings settings,
                CancellationToken cancellationToken) =>
            {
                string? userId = user.Identity?.IsAuthenticated == true
                    ? user.FindFirstValue(ClaimTypes.NameIdentifier)
                    : null;
                IReadOnlyDictionary<string, object?> values = await settings.GetPublicValuesAsync(userId, cancellationToken);
                return TypedResults.Ok(new { settings = values });
            })
            .WithName("api.settings.public");

        routes.MapGet(
            "/settings/me",
            static async (
                ClaimsPrincipal user,
                IKernSettings settings,
                CancellationToken cancellationToken) =>
            {
                string? userId = user.FindFirstValue(ClaimTypes.NameIdentifier);
                if (string.IsNullOrWhiteSpace(userId))
                {
                    return Results.Unauthorized();
                }

                int pageSize = await settings.GetForUserAsync(AppSettings.DefaultPageSize, userId, cancellationToken);
                bool compactMode = await settings.GetForUserAsync(AppSettings.CompactMode, userId, cancellationToken);
                return Results.Ok(new { defaultPageSize = pageSize, compactMode });
            })
            .RequireAuthorization()
            .WithName("api.settings.me.get");

        routes.MapPatch(
            "/settings/me",
            static async (
                UpdateUserSettingsRequest request,
                ClaimsPrincipal user,
                IKernSettings settings,
                CancellationToken cancellationToken) =>
            {
                string? userId = user.FindFirstValue(ClaimTypes.NameIdentifier);
                if (string.IsNullOrWhiteSpace(userId))
                {
                    return Results.Unauthorized();
                }

                if (request.DefaultPageSize.IsPresent)
                {
                    SettingWriteResult res = await settings.SetForUserAsync(
                        AppSettings.DefaultPageSize,
                        userId,
                        request.DefaultPageSize.Value,
                        actorId: userId,
                        cancellationToken: cancellationToken);
                    if (!res.Succeeded)
                    {
                        return Results.ValidationProblem(new Dictionary<string, string[]>(StringComparer.Ordinal)
                        {
                            ["defaultPageSize"] = [res.Error ?? "Invalid value."],
                        });
                    }
                }

                if (request.CompactMode.IsPresent)
                {
                    SettingWriteResult res = await settings.SetForUserAsync(
                        AppSettings.CompactMode,
                        userId,
                        request.CompactMode.Value,
                        actorId: userId,
                        cancellationToken: cancellationToken);
                    if (!res.Succeeded)
                    {
                        return Results.ValidationProblem(new Dictionary<string, string[]>(StringComparer.Ordinal)
                        {
                            ["compactMode"] = [res.Error ?? "Invalid value."],
                        });
                    }
                }

                int pageSize = await settings.GetForUserAsync(AppSettings.DefaultPageSize, userId, cancellationToken);
                bool compactMode = await settings.GetForUserAsync(AppSettings.CompactMode, userId, cancellationToken);
                return Results.Ok(new { defaultPageSize = pageSize, compactMode });
            })
            .RequireAuthorization()
            .WithName("api.settings.me.update");

        routes.MapGet(
            "/admin/settings",
            static async (
                KernSettingsOptions options,
                ISettingStore store,
                CancellationToken cancellationToken) =>
            {
                IReadOnlyList<SettingRecord> globals = await store.ListAsync(SettingScope.Global, string.Empty, cancellationToken);
                Dictionary<string, SettingRecord> byKey = globals.ToDictionary(static r => r.Key, StringComparer.Ordinal);

                object[] items = [.. options.DeclaredSettings.Values
                    .OrderBy(static d => d.Key, StringComparer.Ordinal)
                    .Select(d =>
                    {
                        byKey.TryGetValue(d.Key, out SettingRecord? record);
                        return (object)new
                        {
                            key = d.Key,
                            isSecret = d.IsSecret,
                            isPublic = d.IsPublic,
                            description = d.Description,
                            version = record?.Version ?? 0,
                            value = d.IsSecret
                                ? (record is null ? null : KernSettingsValidation.MaskedSecretValue)
                                : d.DeserializeJson(record is not null ? record.ValueJson : d.SerializeDefaultJson()),
                        };
                    })];

                return TypedResults.Ok(new { settings = items });
            })
            .RequirePermission(AppPermissions.SettingsManage)
            .WithName("api.admin.settings.list");

        routes.MapPatch(
            "/admin/settings",
            static async (
                UpdateGlobalSettingsRequest request,
                ClaimsPrincipal user,
                IKernSettings settings,
                CancellationToken cancellationToken) =>
            {
                string? actorId = user.FindFirstValue(ClaimTypes.NameIdentifier);
                long? lastVersion = null;

                if (request.SiteName.IsPresent)
                {
                    SettingWriteResult res = await settings.SetGlobalAsync(
                        AppSettings.SiteName,
                        request.SiteName.Value ?? string.Empty,
                        request.ExpectedVersion,
                        actorId,
                        cancellationToken);

                    if (res.Status == SettingWriteStatus.Conflict)
                    {
                        return KernConflictProblem.Create(
                            res.Error ?? "Setting was modified concurrently.",
                            resource: AppSettings.SiteName.Key,
                            expectedVersion: request.ExpectedVersion,
                            actualVersion: res.Version);
                    }

                    if (!res.Succeeded)
                    {
                        return Results.ValidationProblem(new Dictionary<string, string[]>(StringComparer.Ordinal)
                        {
                            ["siteName"] = [res.Error ?? "Invalid value."],
                        });
                    }

                    lastVersion = res.Version;
                }

                if (request.DefaultPageSize.IsPresent)
                {
                    SettingWriteResult res = await settings.SetGlobalAsync(
                        AppSettings.DefaultPageSize,
                        request.DefaultPageSize.Value,
                        request.ExpectedVersion,
                        actorId,
                        cancellationToken);

                    if (res.Status == SettingWriteStatus.Conflict)
                    {
                        return KernConflictProblem.Create(
                            res.Error ?? "Setting was modified concurrently.",
                            resource: AppSettings.DefaultPageSize.Key,
                            expectedVersion: request.ExpectedVersion,
                            actualVersion: res.Version);
                    }

                    if (!res.Succeeded)
                    {
                        return Results.ValidationProblem(new Dictionary<string, string[]>(StringComparer.Ordinal)
                        {
                            ["defaultPageSize"] = [res.Error ?? "Invalid value."],
                        });
                    }

                    lastVersion = res.Version;
                }

                return Results.Ok(new
                {
                    siteName = await settings.GetAsync(AppSettings.SiteName, cancellationToken),
                    defaultPageSize = await settings.GetGlobalAsync(AppSettings.DefaultPageSize, cancellationToken),
                    version = lastVersion,
                });
            })
            .RequirePermission(AppPermissions.SettingsManage)
            .WithName("api.admin.settings.update");
    }
}

public sealed record UpdateUserSettingsRequest(
    Sometimes<int> DefaultPageSize,
    Sometimes<bool> CompactMode);

public sealed record UpdateGlobalSettingsRequest(
    Sometimes<string?> SiteName,
    Sometimes<int> DefaultPageSize,
    long? ExpectedVersion = null);
