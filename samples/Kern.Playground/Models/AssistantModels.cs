using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Kern.Inertia;

namespace Kern.Playground.Models;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class StartAssistantRunRequest
{
    [Required(ErrorMessage = "Prompt is required.")]
    [StringLength(500, MinimumLength = 1, ErrorMessage = "Prompt must be between 1 and 500 characters.")]
    public string Prompt { get; set; } = string.Empty;
}

[KernProps]
public sealed record AssistantToolSummary(string Name, string Subsystem, string Description);

[KernProps]
public sealed record AssistantTaskSummary(int Id, string Title, bool Done);

[KernProps]
public sealed record AssistantPageProps(
    string AppName,
    int TaskCount,
    string AgentName,
    string RealtimeHubPath,
    IReadOnlyList<AssistantToolSummary> BuiltInTools,
    IReadOnlyList<AssistantTaskSummary> Tasks);
