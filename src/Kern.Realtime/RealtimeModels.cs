using System.Security.Claims;
using System.Text.Json;

namespace Kern.Realtime;

public sealed record RealtimeMessage(
    string Channel,
    string Event,
    string? PayloadJson,
    DateTimeOffset SentAt);

public sealed record RealtimeClientEvent(
    string Channel,
    string Event,
    JsonElement? Payload,
    DateTimeOffset SentAt);

public sealed record KernChannelContext(
    string Channel,
    ClaimsPrincipal User,
    string ConnectionId,
    IReadOnlyDictionary<string, string> Parameters,
    IServiceProvider Services);

public sealed record KernChannelRegistration(
    string Pattern,
    bool AllowAnonymous,
    Func<KernChannelContext, CancellationToken, ValueTask<bool>>? AuthorizeAsync);
