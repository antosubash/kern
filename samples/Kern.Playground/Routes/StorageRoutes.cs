using Kern.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Kern.Playground.Routes;

public static class StorageRoutes
{
    public static void Map(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);

        routes.MapPost(
            "/storage/files",
            static async (
                HttpRequest request,
                IKernStorage storage,
                CancellationToken cancellationToken) =>
            {
                try
                {
                    StorageObjectMetadata metadata;
                    if (request.HasFormContentType)
                    {
                        IFormCollection form = await request.ReadFormAsync(cancellationToken);
                        IFormFile? file = form.Files.GetFile("file") ?? (form.Files.Count > 0 ? form.Files[0] : null);
                        if (file is null)
                        {
                            return TypedResults.ValidationProblem(new Dictionary<string, string[]>(StringComparer.Ordinal)
                            {
                                ["file"] = ["A multipart file field named 'file' is required."],
                            });
                        }

                        string? requestedKey = form["key"].ToString();
                        string key = !string.IsNullOrWhiteSpace(requestedKey) ? requestedKey : file.FileName;

                        await using Stream uploadStream = file.OpenReadStream();
                        metadata = await storage.PutAsync(
                            key,
                            uploadStream,
                            new StoragePutOptions
                            {
                                ContentType = string.IsNullOrWhiteSpace(file.ContentType) ? "application/octet-stream" : file.ContentType,
                                ContentLength = file.Length,
                            },
                            cancellationToken);
                    }
                    else
                    {
                        string key = request.Query["key"].ToString();
                        if (string.IsNullOrWhiteSpace(key))
                        {
                            return TypedResults.ValidationProblem(new Dictionary<string, string[]>(StringComparer.Ordinal)
                            {
                                ["key"] = ["Query parameter 'key' is required for raw uploads."],
                            });
                        }

                        metadata = await storage.PutAsync(
                            key,
                            request.Body,
                            new StoragePutOptions
                            {
                                ContentType = string.IsNullOrWhiteSpace(request.ContentType) ? "application/octet-stream" : request.ContentType,
                                ContentLength = request.ContentLength,
                            },
                            cancellationToken);
                    }

                    StorageSignedUrl signedDownload = await storage.CreateSignedDownloadUrlAsync(
                        metadata.Key,
                        cancellationToken: cancellationToken);

                    return Results.Created(
                        $"/api/storage/files/{metadata.Key}",
                        new
                        {
                            key = metadata.Key,
                            size = metadata.Size,
                            contentType = metadata.ContentType,
                            etag = metadata.ETag,
                            lastModified = metadata.LastModified,
                            signedDownloadUrl = signedDownload.Url.ToString(),
                            signedDownloadExpiresAt = signedDownload.ExpiresAt,
                        });
                }
                catch (StorageValidationException ex)
                {
                    return TypedResults.ValidationProblem(new Dictionary<string, string[]>(StringComparer.Ordinal)
                    {
                        ["storage"] = [ex.Message],
                    });
                }
            })
            .DisableAntiforgery()
            .WithName("api.storage.files.store");

        routes.MapGet(
            "/storage/files/{*key}",
            static async (
                string key,
                HttpContext httpContext,
                IKernStorage storage,
                CancellationToken cancellationToken) =>
            {
                try
                {
                    StorageObject? obj = await storage.GetAsync(key, cancellationToken);
                    if (obj is null)
                    {
                        return Results.NotFound();
                    }

                    httpContext.Response.Headers.XContentTypeOptions = "nosniff";
                    httpContext.Response.RegisterForDisposeAsync(obj);
                    return Results.Stream(obj.Content, obj.Metadata.ContentType);
                }
                catch (StorageValidationException ex)
                {
                    return TypedResults.ValidationProblem(new Dictionary<string, string[]>(StringComparer.Ordinal)
                    {
                        ["key"] = [ex.Message],
                    });
                }
            })
            .WithName("api.storage.files.show");

        routes.MapGet(
            "/storage/metadata/{*key}",
            static async (
                string key,
                IKernStorage storage,
                CancellationToken cancellationToken) =>
            {
                try
                {
                    StorageObjectMetadata? metadata = await storage.GetMetadataAsync(key, cancellationToken);
                    if (metadata is null)
                    {
                        return Results.NotFound();
                    }

                    StorageSignedUrl signedDownload = await storage.CreateSignedDownloadUrlAsync(
                        metadata.Key,
                        cancellationToken: cancellationToken);

                    return Results.Ok(new
                    {
                        key = metadata.Key,
                        size = metadata.Size,
                        contentType = metadata.ContentType,
                        etag = metadata.ETag,
                        lastModified = metadata.LastModified,
                        customMetadata = metadata.CustomMetadata,
                        signedDownloadUrl = signedDownload.Url.ToString(),
                        signedDownloadExpiresAt = signedDownload.ExpiresAt,
                    });
                }
                catch (StorageValidationException ex)
                {
                    return TypedResults.ValidationProblem(new Dictionary<string, string[]>(StringComparer.Ordinal)
                    {
                        ["key"] = [ex.Message],
                    });
                }
            })
            .WithName("api.storage.files.metadata");

        routes.MapDelete(
            "/storage/files/{*key}",
            static async (
                string key,
                IKernStorage storage,
                CancellationToken cancellationToken) =>
            {
                try
                {
                    bool deleted = await storage.DeleteAsync(key, cancellationToken);
                    return deleted
                        ? Results.Ok(new { deleted = true, key })
                        : Results.NotFound();
                }
                catch (StorageValidationException ex)
                {
                    return TypedResults.ValidationProblem(new Dictionary<string, string[]>(StringComparer.Ordinal)
                    {
                        ["key"] = [ex.Message],
                    });
                }
            })
            .WithName("api.storage.files.destroy");
    }
}
