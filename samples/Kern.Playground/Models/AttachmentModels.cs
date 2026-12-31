using System.ComponentModel.DataAnnotations;
using Kern.Inertia;

namespace Kern.Playground.Models;

[KernProps]
public sealed record AttachmentItem(
    Guid Id,
    int TaskId,
    string FileName,
    string ContentType,
    long Size,
    string UploadMode,
    DateTimeOffset UploadedAt,
    string DownloadPath);

[KernProps]
public sealed record AttachmentsPageProps(
    string AppName,
    int TaskCount,
    int? SelectedTaskId,
    IReadOnlyList<AssistantTaskSummary> Tasks,
    IReadOnlyList<AttachmentItem> Attachments,
    long MaxUploadBytes,
    IReadOnlyList<string> AllowedExtensions);

public sealed class PresignAttachmentRequest
{
    [Range(1, int.MaxValue)]
    public int TaskId { get; set; }

    [Required]
    [StringLength(255, MinimumLength = 1)]
    public string FileName { get; set; } = string.Empty;

    [Required]
    [StringLength(128, MinimumLength = 3)]
    public string ContentType { get; set; } = string.Empty;

    [Range(1, long.MaxValue)]
    public long Size { get; set; }
}

public sealed class ConfirmAttachmentRequest
{
    public Guid UploadId { get; set; }

    [Range(1, int.MaxValue)]
    public int TaskId { get; set; }
}
