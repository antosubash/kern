using System.Globalization;
using Kern.Core.UI;
using Kern.Playground.Components.Pages;
using Kern.Playground.Models;
using Kern.Playground.Services;
using Kern.Storage;
using Kern.Storage.Uploads;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Primitives;

namespace Kern.Playground.Routes;

internal static class AttachmentRouteHelpers
{
    public const string TaskIdFieldName = "taskId";
    private static readonly string[] _allowedQueryParams = ["taskId", "uploaded"];

    public static KernUploadPolicy CreateAttachmentPolicy(KernStorageOptions storageOptions)
    {
        ArgumentNullException.ThrowIfNull(storageOptions);

        KernUploadPolicy policy = KernUploadPolicy.CreateDefault(storageOptions);
        policy.MaxFiles = 1;
        policy.MaxFieldLength = 32;
        policy.AllowedFormFields.Add(TaskIdFieldName);
        return policy;
    }

    public static async Task<(AttachmentItem? Item, IResult? Error)> HandleProxiedUploadAsync(
        HttpRequest request,
        ITaskRepository tasks,
        ITaskAttachmentStore attachments,
        IKernStorage storage,
        KernStorageOptions storageOptions,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        KernUploadPolicy policy = CreateAttachmentPolicy(storageOptions);
        UploadBindingResult binding = await KernUploadBinder.BindAndValidateMultipartAsync(
            request,
            storageOptions,
            policy,
            cancellationToken);

        Dictionary<string, string[]> errors = new(binding.Errors, StringComparer.Ordinal);
        int? taskId = TryValidateTaskIdField(binding, errors);

        if (taskId.HasValue && !await TaskExistsAsync(tasks, taskId.Value, cancellationToken))
        {
            return (null, TypedResults.NotFound(new { error = $"Task {taskId.Value} was not found." }));
        }

        if (!binding.IsValid || errors.Count > 0 || !taskId.HasValue)
        {
            return (null, TypedResults.ValidationProblem(errors));
        }

        ValidatedUploadFile file = binding.Files[0];
        Guid attachmentId = Guid.CreateVersion7();
        string objectKey = KernUploadBinder.BuildSafeObjectKey(file.SafeFileName, attachmentId, $"tasks/{taskId.Value}");

        await using Stream uploadStream = file.File.OpenReadStream();
        StorageObjectMetadata stored = await storage.PutAsync(
            objectKey,
            uploadStream,
            new StoragePutOptions
            {
                ContentType = file.ContentType,
                ContentLength = file.Size,
            },
            cancellationToken);

        AttachmentItem item = attachments.Add(
            taskId.Value,
            stored.Key,
            file.SafeFileName,
            stored.ContentType,
            stored.Size,
            "proxied",
            timeProvider.GetUtcNow(),
            attachmentId);

        return (item, null);
    }

    public static async Task<IResult> RenderSsrAttachmentsAsync(
        HttpContext httpContext,
        ITaskRepository tasks,
        ITaskAttachmentStore attachments,
        KernStorageOptions storageOptions,
        IAntiforgery antiforgery,
        int? selectedTaskId,
        int statusCode,
        string? successMessage,
        IReadOnlyDictionary<string, string[]>? errors,
        CancellationToken cancellationToken)
    {
        AntiforgeryTokenSet tokens = antiforgery.GetAndStoreTokens(httpContext);
        IReadOnlyList<TaskItem> allTasks = await tasks.GetAllAsync(cancellationToken);
        AssistantTaskSummary[] taskSummaries = [.. allTasks.Select(static t => new AssistantTaskSummary(t.Id, t.Title, t.Done))];
        KernUploadPolicy policy = CreateAttachmentPolicy(storageOptions);
        KernUiContext uiContext = KernUiContext.FromHttpContext(httpContext);

        return new RazorComponentResult<SsrAttachmentsPage>(
            new
            {
                AppName = "Kern Playground",
                Tasks = taskSummaries,
                Attachments = attachments.List(selectedTaskId),
                SelectedTaskId = selectedTaskId,
                MaxUploadBytes = Math.Min(policy.MaxFileBytes, storageOptions.MaxUploadBytes),
                AllowedExtensions = policy.AllowedExtensions.Order(StringComparer.Ordinal).ToArray(),
                AntiforgeryFieldName = tokens.FormFieldName,
                AntiforgeryToken = tokens.RequestToken ?? string.Empty,
                SuccessMessage = successMessage,
                Errors = errors,
                UiContext = uiContext,
            })
        {
            StatusCode = statusCode,
        };
    }

    public static int? TryValidateTaskIdField(UploadBindingResult binding, Dictionary<string, string[]> errors)
    {
        if (!binding.Fields.TryGetValue(TaskIdFieldName, out string? rawTaskId) || string.IsNullOrWhiteSpace(rawTaskId))
        {
            if (!errors.ContainsKey(TaskIdFieldName))
            {
                errors[TaskIdFieldName] = ["A valid taskId is required."];
            }

            return null;
        }

        if (!int.TryParse(rawTaskId, NumberStyles.Integer, CultureInfo.InvariantCulture, out int taskId) || taskId <= 0)
        {
            errors[TaskIdFieldName] = ["Task ID must be a positive integer."];
            return null;
        }

        return taskId;
    }

    public static bool TryParseOptionalTaskId(IQueryCollection query, out int? taskId, out IResult? error)
    {
        taskId = null;
        error = null;

        foreach (string key in query.Keys)
        {
            if (!_allowedQueryParams.Contains(key, StringComparer.Ordinal))
            {
                error = TypedResults.ValidationProblem(new Dictionary<string, string[]>(StringComparer.Ordinal)
                {
                    [key] = [$"Unknown query parameter '{key}' is not allowed."],
                });
                return false;
            }
        }

        if (!query.TryGetValue("taskId", out StringValues raw) || raw.Count == 0 || string.IsNullOrWhiteSpace(raw[0]))
        {
            return true;
        }

        if (raw.Count != 1 ||
            !int.TryParse(raw[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) ||
            parsed <= 0)
        {
            error = TypedResults.ValidationProblem(new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                ["taskId"] = ["Query parameter 'taskId' must be a positive integer."],
            });
            return false;
        }

        taskId = parsed;
        return true;
    }

    public static async Task<bool> TaskExistsAsync(ITaskRepository tasks, int taskId, CancellationToken cancellationToken)
    {
        IReadOnlyList<TaskItem> allTasks = await tasks.GetAllAsync(cancellationToken);
        return allTasks.Any(item => item.Id == taskId);
    }
}
