using System.Globalization;
using Kern.Core.Notifications;

namespace Kern.Playground.Notifications;

public sealed class TaskAssignedNotification : INotification
{
    private static readonly string[] _channels =
    [
        KernNotificationDefaults.DatabaseChannel,
        KernNotificationDefaults.MailChannel,
        KernNotificationDefaults.RealtimeChannel,
    ];

    public TaskAssignedNotification(int taskId, string taskTitle, string assignedBy)
    {
        TaskId = taskId;
        TaskTitle = taskTitle;
        AssignedBy = assignedBy;
        Data = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["taskId"] = taskId.ToString(CultureInfo.InvariantCulture),
        };
    }

    public int TaskId { get; }

    public string TaskTitle { get; }

    public string AssignedBy { get; }

    public string Type => "task.assigned";

    public string Title => $"Task assigned: {TaskTitle}";

    public string Body => $"{AssignedBy} assigned task #{TaskId} ('{TaskTitle}') to you.";

    public string Href => "/tasks";

    public IReadOnlyList<string> Channels => _channels;

    public IReadOnlyDictionary<string, string> Data { get; }
}
