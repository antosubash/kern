using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;

namespace Kern.AI.Structured;

/// <summary>
/// Raised when an AI model returns empty, malformed, or schema-incompatible JSON for a structured response.
/// </summary>
public sealed class KernStructuredOutputException : InvalidOperationException
{
    public KernStructuredOutputException()
    {
    }

    public KernStructuredOutputException(string message)
        : base(message)
    {
    }

    public KernStructuredOutputException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Typed structured output deserialized from an <see cref="IChatClient"/> response alongside the raw <see cref="ChatResponse"/>.
/// </summary>
public sealed record KernStructuredResponse<T>(T Value, ChatResponse RawResponse);

/// <summary>
/// Strict structured JSON output helpers over <see cref="IChatClient"/> enforcing
/// <see cref="JsonUnmappedMemberHandling.Disallow"/>.
/// </summary>
public static class KernStructuredOutputExtensions
{
    private static readonly JsonSerializerOptions _strictJsonOptions = CreateStrictJsonOptions();

    public static Task<KernStructuredResponse<T>> GetStructuredResponseAsync<T>(
        this IChatClient chatClient,
        string prompt,
        ChatOptions? options = null,
        JsonSerializerOptions? jsonOptions = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chatClient);
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);

        return GetStructuredResponseAsync<T>(
            chatClient,
            [new ChatMessage(ChatRole.User, prompt)],
            options,
            jsonOptions,
            cancellationToken);
    }

    public static async Task<KernStructuredResponse<T>> GetStructuredResponseAsync<T>(
        this IChatClient chatClient,
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        JsonSerializerOptions? jsonOptions = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chatClient);
        ArgumentNullException.ThrowIfNull(messages);

        JsonSerializerOptions effectiveJsonOptions = _strictJsonOptions;
        if (jsonOptions is not null)
        {
            if (jsonOptions.UnmappedMemberHandling != JsonUnmappedMemberHandling.Disallow)
            {
                throw new ArgumentException(
                    "Structured output requires JsonSerializerOptions.UnmappedMemberHandling to be JsonUnmappedMemberHandling.Disallow.",
                    nameof(jsonOptions));
            }

            effectiveJsonOptions = jsonOptions;
        }

        ChatOptions effectiveChatOptions = options?.Clone() ?? new ChatOptions();
        effectiveChatOptions.ResponseFormat ??= ChatResponseFormat.ForJsonSchema<T>(effectiveJsonOptions);

        ChatResponse response = await chatClient.GetResponseAsync(messages, effectiveChatOptions, cancellationToken);
        string jsonPayload = ExtractJsonPayload(response.Text);

        if (string.IsNullOrWhiteSpace(jsonPayload))
        {
            throw new KernStructuredOutputException(
                $"Model returned an empty response when structured JSON for '{typeof(T).Name}' was expected.");
        }

        T? value;
        try
        {
            value = JsonSerializer.Deserialize<T>(jsonPayload, effectiveJsonOptions);
        }
        catch (JsonException ex)
        {
            throw new KernStructuredOutputException(
                $"Structured output failed strict validation for '{typeof(T).Name}': {ex.Message}",
                ex);
        }

        if (value is null)
        {
            throw new KernStructuredOutputException(
                $"Structured output deserialized to null for '{typeof(T).Name}'.");
        }

        return new KernStructuredResponse<T>(value, response);
    }

    private static JsonSerializerOptions CreateStrictJsonOptions() =>
        new(JsonSerializerDefaults.Web)
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        };

    private static string ExtractJsonPayload(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        ReadOnlySpan<char> trimmed = text.AsSpan().Trim();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            return trimmed.ToString();
        }

        int firstNewline = trimmed.IndexOf('\n');
        if (firstNewline < 0)
        {
            return trimmed.ToString();
        }

        ReadOnlySpan<char> inner = trimmed[(firstNewline + 1)..];
        int closingFence = inner.LastIndexOf("```", StringComparison.Ordinal);
        if (closingFence >= 0)
        {
            inner = inner[..closingFence];
        }

        return inner.Trim().ToString();
    }
}
