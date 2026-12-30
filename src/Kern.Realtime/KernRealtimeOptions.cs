namespace Kern.Realtime;

public sealed class KernRealtimeOptions
{
    public string HubPath { get; set; } = "/_kern/realtime";

    /// <summary>
    /// When set, registers the multi-node PostgreSQL <c>LISTEN</c>/<c>NOTIFY</c> backplane; when null, registers the in-memory backplane for tests and zero-config local dev.
    /// </summary>
    public string? PostgresConnectionString { get; set; }

    public string PostgresChannel { get; set; } = "kern_realtime";

    /// <summary>
    /// Maximum UTF-8 byte length of the serialized envelope. Kept safely below PostgreSQL's 8,000-byte <c>NOTIFY</c> limit.
    /// </summary>
    public int MaxPayloadBytes { get; set; } = 7000;

    public TimeSpan ReconnectMin { get; set; } = TimeSpan.FromMilliseconds(50);

    public TimeSpan ReconnectMax { get; set; } = TimeSpan.FromSeconds(2);

    public IList<KernChannelRegistration> Channels { get; } = [];

    public KernRealtimeOptions AddPublicChannel(string pattern)
    {
        Channels.Add(new KernChannelRegistration(pattern, AllowAnonymous: true, AuthorizeAsync: null));
        return this;
    }

    public KernRealtimeOptions AddChannel(
        string pattern,
        Func<KernChannelContext, CancellationToken, ValueTask<bool>>? authorizeAsync = null)
    {
        Channels.Add(new KernChannelRegistration(pattern, AllowAnonymous: false, AuthorizeAsync: authorizeAsync));
        return this;
    }
}
