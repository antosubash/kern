using System.Text.Json;
using System.Text.Json.Serialization;
using Kern.Core.Webhooks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Kern.Playground.Routes;

#pragma warning disable CA1054, CA1056 // JSON request DTO accepts raw URL string for strict validation.
public sealed record CreateWebhookEndpointRequest(
    string Url,
    string Secret,
    IReadOnlyList<string> EventTypes);
#pragma warning restore CA1054, CA1056

public sealed record IncomingWebhookPayload(
    string EventType,
    string? ReferenceId = null);

public static class WebhookRoutes
{
    private static readonly JsonSerializerOptions _strictJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    public static void Map(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);

        routes.MapGet(
            "/webhooks/endpoints",
            static async (IWebhookStore store, CancellationToken cancellationToken) =>
            {
                await store.EnsureSchemaAsync(cancellationToken);
                IReadOnlyList<WebhookEndpointRecord> endpoints = await store.ListEndpointsAsync(
                    includeDisabled: true,
                    limit: 100,
                    cancellationToken);
                return TypedResults.Ok(endpoints.Select(MapEndpointSummary));
            })
            .RequireAuthorization()
            .WithName("api.webhooks.endpoints.index");

        routes.MapPost(
            "/webhooks/endpoints",
            static async Task<IResult> (
                HttpContext httpContext,
                IWebhookStore store,
                KernWebhookOptions webhookOptions,
                CancellationToken cancellationToken) =>
            {
                CreateWebhookEndpointRequest? request;
                try
                {
                    request = await JsonSerializer.DeserializeAsync<CreateWebhookEndpointRequest>(
                        httpContext.Request.Body,
                        _strictJsonOptions,
                        cancellationToken);
                }
                catch (JsonException)
                {
                    return TypedResults.Problem(
                        title: "Invalid Webhook Endpoint Request",
                        detail: "Request body must be valid JSON matching { url, secret, eventTypes } with no unknown fields.",
                        statusCode: StatusCodes.Status400BadRequest);
                }

                if (request is null)
                {
                    return TypedResults.Problem(
                        title: "Invalid Webhook Endpoint Request",
                        detail: "Request body must not be null.",
                        statusCode: StatusCodes.Status400BadRequest);
                }

                Dictionary<string, string[]> errors = new(StringComparer.Ordinal);
                if (!WebhookValidation.TryValidateEndpointUrl(request.Url, webhookOptions.AllowInsecureHttp, out _, out string? urlError))
                {
                    errors["url"] = [urlError!];
                }

                if (!WebhookValidation.TryValidateSecret(request.Secret, out string? secretError))
                {
                    errors["secret"] = [secretError!];
                }

                if (!WebhookValidation.TryValidateEventTypes(request.EventTypes, out IReadOnlyList<string> eventTypes, out string? eventError))
                {
                    errors["eventTypes"] = [eventError!];
                }

                if (errors.Count > 0)
                {
                    return TypedResults.ValidationProblem(errors);
                }

                await store.EnsureSchemaAsync(cancellationToken);
                WebhookEndpointRecord created = await store.CreateEndpointAsync(
                    new WebhookEndpointRegistration(request.Url, request.Secret, eventTypes),
                    cancellationToken);

                return TypedResults.Created($"/api/webhooks/endpoints/{created.Id:D}", MapEndpointSummary(created));
            })
            .RequireAuthorization()
            .WithName("api.webhooks.endpoints.store");

        routes.MapDelete(
            "/webhooks/endpoints/{id:guid}",
            static async (Guid id, IWebhookStore store, CancellationToken cancellationToken) =>
            {
                await store.EnsureSchemaAsync(cancellationToken);
                bool deleted = await store.DeleteEndpointAsync(id, cancellationToken);
                return deleted ? Results.NoContent() : Results.NotFound();
            })
            .RequireAuthorization()
            .WithName("api.webhooks.endpoints.destroy");

        routes.MapGet(
            "/webhooks/deliveries",
            static async (Guid? endpointId, IWebhookStore store, CancellationToken cancellationToken) =>
            {
                await store.EnsureSchemaAsync(cancellationToken);
                IReadOnlyList<WebhookDeliveryRecord> deliveries = await store.ListDeliveriesAsync(
                    endpointId,
                    limit: 100,
                    cancellationToken);
                return TypedResults.Ok(deliveries);
            })
            .RequireAuthorization()
            .WithName("api.webhooks.deliveries.index");

        routes.MapPost(
            "/webhooks/incoming",
            static async Task<IResult> (HttpContext httpContext, CancellationToken cancellationToken) =>
            {
                IncomingWebhookPayload? payload;
                try
                {
                    payload = await JsonSerializer.DeserializeAsync<IncomingWebhookPayload>(
                        httpContext.Request.Body,
                        _strictJsonOptions,
                        cancellationToken);
                }
                catch (JsonException)
                {
                    return TypedResults.Problem(
                        title: "Invalid Webhook Payload",
                        detail: "Incoming webhook JSON payload is malformed or contains unknown fields.",
                        statusCode: StatusCodes.Status400BadRequest);
                }

                string? error = null;
                if (payload is null || !WebhookValidation.TryValidateEventType(payload.EventType, allowWildcard: false, out error))
                {
                    return TypedResults.ValidationProblem(new Dictionary<string, string[]>(StringComparer.Ordinal)
                    {
                        ["eventType"] = [error ?? "eventType is required."],
                    });
                }

                return TypedResults.Ok(new
                {
                    accepted = true,
                    eventType = payload.EventType,
                    referenceId = payload.ReferenceId,
                });
            })
            .VerifyWebhookSignature("playground")
            .WithName("api.webhooks.incoming");
    }

    private static object MapEndpointSummary(WebhookEndpointRecord endpoint) => new
    {
        id = endpoint.Id,
        url = WebhookValidation.RedactUrl(endpoint.Url),
        eventTypes = endpoint.EventTypes,
        enabled = endpoint.Enabled,
        consecutiveFailures = endpoint.ConsecutiveFailures,
        disabledAt = endpoint.DisabledAt,
        disabledReason = endpoint.DisabledReason,
        createdAt = endpoint.CreatedAt,
        updatedAt = endpoint.UpdatedAt,
    };
}
