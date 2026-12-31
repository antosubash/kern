using System.Globalization;
using Kern.Inertia;
using Kern.Playground.Models;
using Kern.Playground.Services;
using Kern.Storage;
using Kern.Storage.Uploads;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Kern.Playground.Routes;

public static class AttachmentRoutes
{
    public const string TaskIdFieldName = AttachmentRouteHelpers.TaskIdFieldName;

    public static void MapWeb(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);

        routes.MapGet("/attachments", ShowInertiaPage).WithName("attachments.index");
        routes.MapPost("/attachments", StoreInertiaUpload)
            .DisableAntiforgery()
            .WithName("attachments.store");

        routes.MapGet("/ssr/attachments", ShowSsrPage).WithName("ssr.attachments.index");
        routes.MapPost("/ssr/attachments", StoreSsrUpload)
            .DisableAntiforgery()
            .WithName("ssr.attachments.store");
    }

    public static void MapApi(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);

        routes.MapGet("/attachments", ListApiAttachments).WithName("api.attachments.index");
        routes.MapPost("/attachments", StoreApiUpload)
            .DisableAntiforgery()
            .WithName("api.attachments.store");
        routes.MapPost("/attachments/presign", PresignApiUpload).WithName("api.attachments.presign");
        routes.MapPut("/attachments/direct/{uploadId:guid}", ReceiveDirectLocalUpload)
            .DisableAntiforgery()
            .WithName("api.attachments.direct");
        routes.MapPost("/attachments/confirm", ConfirmApiUpload).WithName("api.attachments.confirm");
        routes.MapGet("/attachments/{id:guid}/download", DownloadAttachment).WithName("api.attachments.download");
        routes.MapDelete("/attachments/{id:guid}", DeleteAttachment).WithName("api.attachments.destroy");
    }

    private static async Task<IResult> ShowInertiaPage(
        HttpContext httpContext,
        ITaskRepository tasks,
        ITaskAttachmentStore attachments,
        KernStorageOptions storageOptions,
        CancellationToken cancellationToken)
    {
        if (!AttachmentRouteHelpers.TryParseOptionalTaskId(httpContext.Request.Query, out int? taskId, out IResult? queryError))
        {
            return queryError!;
        }

        IReadOnlyList<TaskItem> allTasks = await tasks.GetAllAsync(cancellationToken);
        AssistantTaskSummary[] taskSummaries = [.. allTasks.Select(static t => new AssistantTaskSummary(t.Id, t.Title, t.Done))];
        IReadOnlyList<AttachmentItem> items = attachments.List(taskId);
        KernUploadPolicy policy = AttachmentRouteHelpers.CreateAttachmentPolicy(storageOptions);

        return Kern.Inertia.Inertia.Render(
            "Attachments",
            new InertiaProps
            {
                ["selectedTaskId"] = taskId,
                ["tasks"] = taskSummaries,
                ["attachments"] = items,
                ["maxUploadBytes"] = Math.Min(policy.MaxFileBytes, storageOptions.MaxUploadBytes),
                ["allowedExtensions"] = policy.AllowedExtensions.Order(StringComparer.Ordinal).ToArray(),
            });
    }

    private static async Task<IResult> StoreInertiaUpload(
        HttpRequest request,
        ITaskRepository tasks,
        ITaskAttachmentStore attachments,
        IKernStorage storage,
        KernStorageOptions storageOptions,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        (AttachmentItem? item, IResult? error) = await AttachmentRouteHelpers.HandleProxiedUploadAsync(
            request,
            tasks,
            attachments,
            storage,
            storageOptions,
            timeProvider,
            cancellationToken);

        return error is not null || item is null
            ? error!
            : Results.Redirect($"/attachments?taskId={item.TaskId.ToString(CultureInfo.InvariantCulture)}");
    }

    private static async Task<IResult> ShowSsrPage(
        HttpContext httpContext,
        ITaskRepository tasks,
        ITaskAttachmentStore attachments,
        KernStorageOptions storageOptions,
        IAntiforgery antiforgery,
        CancellationToken cancellationToken)
    {
        if (!AttachmentRouteHelpers.TryParseOptionalTaskId(httpContext.Request.Query, out int? taskId, out IResult? queryError))
        {
            return queryError!;
        }

        bool uploaded = string.Equals(httpContext.Request.Query["uploaded"].ToString(), "1", StringComparison.Ordinal);
        return await AttachmentRouteHelpers.RenderSsrAttachmentsAsync(
            httpContext,
            tasks,
            attachments,
            storageOptions,
            antiforgery,
            taskId,
            statusCode: StatusCodes.Status200OK,
            successMessage: uploaded ? "Attachment uploaded and verified." : null,
            errors: null,
            cancellationToken);
    }

    private static async Task<IResult> StoreSsrUpload(
        HttpContext httpContext,
        ITaskRepository tasks,
        ITaskAttachmentStore attachments,
        IKernStorage storage,
        KernStorageOptions storageOptions,
        IAntiforgery antiforgery,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        try
        {
            await antiforgery.ValidateRequestAsync(httpContext);
        }
        catch (AntiforgeryValidationException)
        {
            return await AttachmentRouteHelpers.RenderSsrAttachmentsAsync(
                httpContext,
                tasks,
                attachments,
                storageOptions,
                antiforgery,
                selectedTaskId: null,
                statusCode: StatusCodes.Status400BadRequest,
                successMessage: null,
                errors: new Dictionary<string, string[]>(StringComparer.Ordinal)
                {
                    ["form"] = ["The form security token is missing or expired. Reload the page and try again."],
                },
                cancellationToken);
        }

        KernUploadPolicy policy = AttachmentRouteHelpers.CreateAttachmentPolicy(storageOptions);
        UploadBindingResult binding = await KernUploadBinder.BindAndValidateMultipartAsync(
            httpContext.Request,
            storageOptions,
            policy,
            cancellationToken);

        Dictionary<string, string[]> errors = new(binding.Errors, StringComparer.Ordinal);
        int? taskId = AttachmentRouteHelpers.TryValidateTaskIdField(binding, errors);

        if (taskId.HasValue && !await AttachmentRouteHelpers.TaskExistsAsync(tasks, taskId.Value, cancellationToken))
        {
            errors[TaskIdFieldName] = [$"Task {taskId.Value} was not found."];
        }

        if (!binding.IsValid || errors.Count > 0 || !taskId.HasValue)
        {
            return await AttachmentRouteHelpers.RenderSsrAttachmentsAsync(
                httpContext,
                tasks,
                attachments,
                storageOptions,
                antiforgery,
                taskId,
                statusCode: StatusCodes.Status400BadRequest,
                successMessage: null,
                errors: errors,
                cancellationToken);
        }

        ValidatedUploadFile file = binding.Files[0];
        Guid attachmentId = Guid.CreateVersion7();
        string objectKey = KernUploadBinder.BuildSafeObjectKey(file.SafeFileName, attachmentId, $"tasks/{taskId.Value}");

        await using Stream uploadStream = file.File.OpenReadStream();
        StorageObjectMetadata stored = await storage.PutAsync(
            objectKey,
            uploadStream,
            new StoragePutOptions { ContentType = file.ContentType, ContentLength = file.Size },
            cancellationToken);

        _ = attachments.Add(
            taskId.Value,
            stored.Key,
            file.SafeFileName,
            stored.ContentType,
            stored.Size,
            "proxied",
            timeProvider.GetUtcNow(),
            attachmentId);

        return Results.Redirect($"/ssr/attachments?taskId={taskId.Value.ToString(CultureInfo.InvariantCulture)}&uploaded=1");
    }

    private static IResult ListApiAttachments(HttpContext httpContext, ITaskAttachmentStore attachments)
    {
        if (!AttachmentRouteHelpers.TryParseOptionalTaskId(httpContext.Request.Query, out int? taskId, out IResult? queryError))
        {
            return queryError!;
        }

        return TypedResults.Ok(attachments.List(taskId));
    }

    private static async Task<IResult> StoreApiUpload(
        HttpRequest request,
        ITaskRepository tasks,
        ITaskAttachmentStore attachments,
        IKernStorage storage,
        KernStorageOptions storageOptions,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        (AttachmentItem? item, IResult? error) = await AttachmentRouteHelpers.HandleProxiedUploadAsync(
            request,
            tasks,
            attachments,
            storage,
            storageOptions,
            timeProvider,
            cancellationToken);

        return error is not null || item is null
            ? error!
            : TypedResults.Created($"/api/attachments/{item.Id:D}", item);
    }

    private static async Task<IResult> PresignApiUpload(
        PresignAttachmentRequest request,
        ITaskRepository tasks,
        IKernStorage storage,
        IKernUploadCoordinator coordinator,
        KernStorageOptions storageOptions,
        CancellationToken cancellationToken)
    {
        if (!await AttachmentRouteHelpers.TaskExistsAsync(tasks, request.TaskId, cancellationToken))
        {
            return TypedResults.NotFound(new { error = $"Task {request.TaskId} was not found." });
        }

        KernUploadPolicy policy = AttachmentRouteHelpers.CreateAttachmentPolicy(storageOptions);
        try
        {
            PresignUploadResult presigned = await coordinator.CreatePresignedUploadAsync(
                new PresignUploadRequest(
                    FileName: request.FileName,
                    ContentType: request.ContentType,
                    Size: request.Size,
                    KeyPrefix: $"tasks/{request.TaskId.ToString(CultureInfo.InvariantCulture)}"),
                policy,
                cancellationToken);

            // For local/in-memory dev drivers, route the signed PUT query through Playground's signature-verifying receiver.
            string uploadUrl = string.Equals(storage.DriverName, "s3", StringComparison.Ordinal)
                ? presigned.UploadUrl.Url.ToString()
                : $"/api/attachments/direct/{presigned.UploadId:D}{presigned.UploadUrl.Url.Query}";

            return TypedResults.Ok(new
            {
                uploadId = presigned.UploadId,
                objectKey = presigned.ObjectKey,
                safeFileName = presigned.SafeFileName,
                uploadUrl,
                method = presigned.UploadUrl.Method,
                contentType = presigned.DeclaredContentType,
                declaredSize = presigned.DeclaredSize,
                expiresAt = presigned.ExpiresAt,
            });
        }
        catch (StorageValidationException ex)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                ["upload"] = [ex.Message],
            });
        }
    }

    private static async Task<IResult> ReceiveDirectLocalUpload(
        Guid uploadId,
        HttpRequest request,
        IKernStorage storage,
        IPendingUploadStore pendingUploads,
        KernStorageOptions storageOptions,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (string.Equals(storage.DriverName, "s3", StringComparison.Ordinal))
        {
            return Results.NotFound();
        }

        PendingUploadRecord? pending = await pendingUploads.GetAsync(uploadId, cancellationToken);
        if (pending is null || string.IsNullOrWhiteSpace(storageOptions.SigningSecret))
        {
            return Results.NotFound();
        }

        Uri signedCandidate = new($"https://localhost/_kern/storage/{pending.ObjectKey}{request.QueryString}");
        if (!KernStorageValidator.VerifySignedUrl(
            signedCandidate,
            pending.ObjectKey,
            "PUT",
            storageOptions.SigningSecret,
            timeProvider.GetUtcNow()))
        {
            return Results.Json(
                new { error = "Upload signature is invalid or expired." },
                statusCode: StatusCodes.Status403Forbidden);
        }

        if (pending.Status != PendingUploadStatus.Pending)
        {
            return Results.Conflict(new { error = "Upload is no longer pending and cannot be overwritten." });
        }

        try
        {
            _ = await storage.PutAsync(
                pending.ObjectKey,
                request.Body,
                new StoragePutOptions
                {
                    ContentType = string.IsNullOrWhiteSpace(request.ContentType)
                        ? "application/octet-stream"
                        : request.ContentType,
                    ContentLength = request.ContentLength,
                },
                cancellationToken);

            return Results.NoContent();
        }
        catch (StorageValidationException ex)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                ["upload"] = [ex.Message],
            });
        }
    }

    private static async Task<IResult> ConfirmApiUpload(
        ConfirmAttachmentRequest request,
        ITaskRepository tasks,
        ITaskAttachmentStore attachments,
        IKernUploadCoordinator coordinator,
        KernStorageOptions storageOptions,
        CancellationToken cancellationToken)
    {
        if (!await AttachmentRouteHelpers.TaskExistsAsync(tasks, request.TaskId, cancellationToken))
        {
            return TypedResults.NotFound(new { error = $"Task {request.TaskId} was not found." });
        }

        KernUploadPolicy policy = AttachmentRouteHelpers.CreateAttachmentPolicy(storageOptions);
        UploadConfirmationResult confirmation = await coordinator.ConfirmUploadAsync(
            request.UploadId,
            policy,
            expectedOwnerId: null,
            cancellationToken);

        if (!confirmation.Confirmed || confirmation.Upload is null || confirmation.Metadata is null)
        {
            return Results.ValidationProblem(confirmation.Errors, statusCode: confirmation.StatusCode);
        }

        AttachmentItem item = attachments.Add(
            request.TaskId,
            confirmation.Upload.ObjectKey,
            confirmation.Upload.SafeFileName,
            confirmation.Metadata.ContentType,
            confirmation.Metadata.Size,
            "direct",
            confirmation.Upload.ConfirmedAt ?? confirmation.Metadata.LastModified,
            confirmation.Upload.UploadId);

        return TypedResults.Created($"/api/attachments/{item.Id:D}", item);
    }

    private static async Task<IResult> DownloadAttachment(
        Guid id,
        HttpContext httpContext,
        ITaskAttachmentStore attachments,
        IKernStorage storage,
        CancellationToken cancellationToken)
    {
        AttachmentItem? item = attachments.Get(id);
        string? objectKey = attachments.GetObjectKey(id);
        if (item is null || objectKey is null)
        {
            return Results.NotFound();
        }

        StorageObject? obj = await storage.GetAsync(objectKey, cancellationToken);
        if (obj is null)
        {
            return Results.NotFound();
        }

        httpContext.Response.Headers.XContentTypeOptions = "nosniff";
        httpContext.Response.RegisterForDisposeAsync(obj);
        return Results.Stream(obj.Content, obj.Metadata.ContentType, fileDownloadName: item.FileName);
    }

    private static async Task<IResult> DeleteAttachment(
        Guid id,
        ITaskAttachmentStore attachments,
        IKernStorage storage,
        CancellationToken cancellationToken)
    {
        StoredAttachmentEntry? removed = attachments.Remove(id);
        if (removed is null)
        {
            return Results.NotFound();
        }

        _ = await storage.DeleteAsync(removed.ObjectKey, cancellationToken);
        return Results.Ok(new { deleted = true, id });
    }
}
