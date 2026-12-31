using System.Collections.Concurrent;
using Kern.Playground.Models;

namespace Kern.Playground.Services;

public interface ITaskAttachmentStore
{
    IReadOnlyList<AttachmentItem> List(int? taskId = null);

    AttachmentItem? Get(Guid id);

    AttachmentItem Add(
        int taskId,
        string objectKey,
        string fileName,
        string contentType,
        long size,
        string uploadMode,
        DateTimeOffset uploadedAt,
        Guid? id = null);

    StoredAttachmentEntry? Remove(Guid id);

    string? GetObjectKey(Guid id);
}

public sealed record StoredAttachmentEntry(AttachmentItem Item, string ObjectKey);

/// <summary>
/// Thread-safe, instance-scoped attachment index for Playground task attachments.
/// </summary>
public sealed class InMemoryTaskAttachmentStore : ITaskAttachmentStore
{
    private readonly ConcurrentDictionary<Guid, StoredAttachmentEntry> _entries = new();

    public IReadOnlyList<AttachmentItem> List(int? taskId = null)
    {
        IEnumerable<StoredAttachmentEntry> query = _entries.Values;
        if (taskId.HasValue)
        {
            query = query.Where(entry => entry.Item.TaskId == taskId.Value);
        }

        return query
            .Select(static entry => entry.Item)
            .OrderByDescending(static item => item.UploadedAt)
            .ThenBy(static item => item.Id)
            .ToArray();
    }

    public AttachmentItem? Get(Guid id) =>
        _entries.TryGetValue(id, out StoredAttachmentEntry? entry) ? entry.Item : null;

    public string? GetObjectKey(Guid id) =>
        _entries.TryGetValue(id, out StoredAttachmentEntry? entry) ? entry.ObjectKey : null;

    public AttachmentItem Add(
        int taskId,
        string objectKey,
        string fileName,
        string contentType,
        long size,
        string uploadMode,
        DateTimeOffset uploadedAt,
        Guid? id = null)
    {
        Guid attachmentId = id ?? Guid.CreateVersion7();
        AttachmentItem item = new(
            Id: attachmentId,
            TaskId: taskId,
            FileName: fileName,
            ContentType: contentType,
            Size: size,
            UploadMode: uploadMode,
            UploadedAt: uploadedAt,
            DownloadPath: $"/api/attachments/{attachmentId:D}/download");

        _entries[attachmentId] = new StoredAttachmentEntry(item, objectKey);
        return item;
    }

    public StoredAttachmentEntry? Remove(Guid id) =>
        _entries.TryRemove(id, out StoredAttachmentEntry? entry) ? entry : null;
}
