using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace Kern.Playground.Services;

/// <summary>
/// Deterministic zero-key <see cref="IChatClient"/> used by <c>Kern.Playground</c> so the Task Assistant runs out of the box locally and in CI.
/// </summary>
public sealed partial class PlaygroundTaskChatClient : IChatClient
{
    private const int _maxToolOutputLength = 1200;

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        cancellationToken.ThrowIfCancellationRequested();

        List<ChatMessage> history = [.. messages];
        Dictionary<string, string> toolNamesByCallId = BuildToolCallNameMap(history);
        int lastPromptIndex = FindLastUserPromptIndex(history);
        List<FunctionResultContent> turnResults = ExtractTurnToolResults(history, lastPromptIndex);

        if (turnResults.Count > 0)
        {
            string summary = SummarizeToolResults(turnResults, toolNamesByCallId);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, summary)));
        }

        string prompt = lastPromptIndex >= 0 ? history[lastPromptIndex].Text ?? string.Empty : string.Empty;
        ChatMessage reply = PlanNextMessage(prompt);
        return Task.FromResult(new ChatResponse(reply));
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ChatResponse response = await GetResponseAsync(messages, options, cancellationToken);
        foreach (ChatResponseUpdate update in response.ToChatResponseUpdates())
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return update;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }

    private static Dictionary<string, string> BuildToolCallNameMap(List<ChatMessage> history)
    {
        Dictionary<string, string> names = new(StringComparer.Ordinal);
        foreach (ChatMessage message in history)
        {
            foreach (FunctionCallContent call in message.Contents.OfType<FunctionCallContent>())
            {
                if (!string.IsNullOrEmpty(call.CallId))
                {
                    names[call.CallId] = call.Name;
                }
            }
        }

        return names;
    }

    private static int FindLastUserPromptIndex(List<ChatMessage> history)
    {
        for (int index = history.Count - 1; index >= 0; index--)
        {
            ChatMessage message = history[index];
            if (message.Role == ChatRole.User &&
                !message.Contents.OfType<ToolApprovalResponseContent>().Any() &&
                !string.IsNullOrWhiteSpace(message.Text))
            {
                return index;
            }
        }

        return -1;
    }

    private static List<FunctionResultContent> ExtractTurnToolResults(List<ChatMessage> history, int lastPromptIndex)
    {
        List<FunctionResultContent> results = [];
        int startIndex = lastPromptIndex >= 0 ? lastPromptIndex + 1 : 0;

        for (int index = startIndex; index < history.Count; index++)
        {
            foreach (FunctionResultContent result in history[index].Contents.OfType<FunctionResultContent>())
            {
                results.Add(result);
            }
        }

        return results;
    }

    private static ChatMessage PlanNextMessage(string prompt)
    {
        if (prompt.Contains("complete", StringComparison.OrdinalIgnoreCase))
        {
            int taskId = ParseTaskId(prompt);
            Dictionary<string, object?> args = new(StringComparer.Ordinal) { ["taskId"] = taskId };
            return new ChatMessage(
                ChatRole.Assistant,
                [new FunctionCallContent($"call-complete-{taskId}", "complete_task", args)]);
        }

        if (prompt.Contains("route", StringComparison.OrdinalIgnoreCase))
        {
            return new ChatMessage(
                ChatRole.Assistant,
                [new FunctionCallContent("call-routes", "kern_list_routes", new Dictionary<string, object?>(StringComparer.Ordinal))]);
        }

        if (prompt.Contains("queue", StringComparison.OrdinalIgnoreCase))
        {
            Dictionary<string, object?> args = new(StringComparer.Ordinal) { ["queue"] = "default" };
            return new ChatMessage(
                ChatRole.Assistant,
                [new FunctionCallContent("call-queue", "kern_queue_status", args)]);
        }

        if (prompt.Contains("list", StringComparison.OrdinalIgnoreCase) ||
            prompt.Contains("task", StringComparison.OrdinalIgnoreCase))
        {
            return new ChatMessage(
                ChatRole.Assistant,
                [new FunctionCallContent("call-list-tasks", "list_tasks", new Dictionary<string, object?>(StringComparer.Ordinal))]);
        }

        return new ChatMessage(
            ChatRole.Assistant,
            "Try asking to list routes, check queue status, list tasks, or complete task 1.");
    }

    private static string SummarizeToolResults(
        List<FunctionResultContent> results,
        Dictionary<string, string> toolNamesByCallId)
    {
        List<string> lines = new(results.Count);

        foreach (FunctionResultContent result in results)
        {
            string toolName = result.CallId is not null && toolNamesByCallId.TryGetValue(result.CallId, out string? name)
                ? name
                : "tool";
            string output = result.Exception is not null
                ? result.Exception.Message
                : FormatToolResult(result.Result);

            if (string.Equals(toolName, "complete_task", StringComparison.Ordinal))
            {
                bool rejected =
                    output.Contains("rejected", StringComparison.OrdinalIgnoreCase) ||
                    output.Contains("denied", StringComparison.OrdinalIgnoreCase);

                lines.Add(rejected
                    ? $"Task completion was rejected: {CapOutput(output)}"
                    : CapOutput(output));
            }
            else if (string.Equals(toolName, "kern_list_routes", StringComparison.Ordinal))
            {
                lines.Add($"Registered routes:\n{CapOutput(output)}");
            }
            else if (string.Equals(toolName, "kern_queue_status", StringComparison.Ordinal))
            {
                lines.Add($"Queue status:\n{CapOutput(output)}");
            }
            else if (string.Equals(toolName, "list_tasks", StringComparison.Ordinal))
            {
                lines.Add($"Current tasks:\n{CapOutput(output)}");
            }
            else
            {
                lines.Add($"Tool '{toolName}' result:\n{CapOutput(output)}");
            }
        }

        return string.Join("\n\n", lines);
    }

    private static string FormatToolResult(object? value) => value switch
    {
        null => "(no output)",
        string text => text,
        JsonElement element => element.GetRawText(),
        _ => JsonSerializer.Serialize(value, AIJsonUtilities.DefaultOptions),
    };

    private static string CapOutput(string text)
    {
        string trimmed = text.Trim();
        if (trimmed.Length <= _maxToolOutputLength)
        {
            return trimmed;
        }

        return string.Concat(trimmed.AsSpan(0, _maxToolOutputLength), "…");
    }

    private static int ParseTaskId(string prompt)
    {
        Match match = TaskIdRegex().Match(prompt);
        if (match.Success &&
            int.TryParse(match.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) &&
            parsed > 0)
        {
            return parsed;
        }

        return 1;
    }

    [GeneratedRegex(@"(?<!\d)(\d+)(?!\d)", RegexOptions.CultureInvariant)]
    private static partial Regex TaskIdRegex();
}
