using Kern.Core;
using Kern.Realtime;

namespace Kern.Tests;

public sealed class RealtimeValidationTests
{
    [Fact]
    public void Validator_CollectsAllStartupErrorsWithoutLeakingSecret()
    {
        const string secretSentinel = "SUPER_SECRET_SENTINEL_9f3c2a1b";

        KernRealtimeOptions options = new()
        {
            HubPath = "bad path?q#frag",
            PostgresChannel = "Bad-Channel",
            MaxPayloadBytes = 128,
            ReconnectMin = TimeSpan.Zero,
            ReconnectMax = TimeSpan.FromMilliseconds(-1),
            PostgresConnectionString = $"Host=127.0.0.1;Password={secretSentinel};UnknownKey=1",
        };

        _ = options.AddPublicChannel(string.Empty);
        _ = options.AddPublicChannel("Tasks");
        _ = options.AddPublicChannel("1tasks");
        _ = options.AddPublicChannel("tasks::1");
        _ = options.AddPublicChannel("tasks:{1bad}");
        _ = options.AddPublicChannel("org:{id}:tasks:{id}");
        _ = options.AddPublicChannel("tasks:{id}");
        _ = options.AddPublicChannel("tasks:{taskId}");

        KernStartupException exception = Assert.Throws<KernStartupException>(
            () => KernRealtimeValidator.Validate(options));

        Assert.DoesNotContain(secretSentinel, exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.All(
            exception.Errors,
            error => Assert.DoesNotContain(secretSentinel, error, StringComparison.OrdinalIgnoreCase));

        Assert.Contains(exception.Errors, static e => e.Contains("HubPath must start with '/'", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("whitespace", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("'?' or '#'", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("PostgresChannel", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("MaxPayloadBytes", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("ReconnectMin", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("ReconnectMax", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("ConnectionString", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("null or empty", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("'Tasks'", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("'1tasks'", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("'tasks::1'", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("'tasks:{1bad}'", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("duplicate parameter '{id}'", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("skeleton 'tasks:{*}'", StringComparison.Ordinal));

        // Verify the remaining boundary conditions (too-short HubPath and MaxPayloadBytes > 7500).
        KernRealtimeOptions boundaryOptions = new()
        {
            HubPath = "/",
            MaxPayloadBytes = 7501,
            ReconnectMin = TimeSpan.FromSeconds(2),
            ReconnectMax = TimeSpan.FromSeconds(1),
        };

        KernStartupException boundaryException = Assert.Throws<KernStartupException>(
            () => KernRealtimeValidator.Validate(boundaryOptions));

        Assert.Contains(boundaryException.Errors, static e => e.Contains("HubPath length", StringComparison.Ordinal));
        Assert.Contains(boundaryException.Errors, static e => e.Contains("MaxPayloadBytes", StringComparison.Ordinal));
        Assert.Contains(boundaryException.Errors, static e => e.Contains("ReconnectMax", StringComparison.Ordinal));
    }

    [Fact]
    public void ChannelRegistry_MatchesExactAndParameterizedChannels()
    {
        KernRealtimeOptions options = new();
        _ = options.AddPublicChannel("system:status");
        _ = options.AddChannel("workflows:{runId}");
        _ = options.AddChannel("org:{orgId}:tasks:{taskId}");

        KernChannelRegistry registry = new(options);

        Assert.True(registry.TryMatch("system:status", out KernChannelRegistration? exact, out IReadOnlyDictionary<string, string> exactParams));
        Assert.NotNull(exact);
        Assert.Equal("system:status", exact.Pattern);
        Assert.True(exact.AllowAnonymous);
        Assert.Empty(exactParams);

        Assert.True(registry.TryMatch("workflows:abc-123", out KernChannelRegistration? single, out IReadOnlyDictionary<string, string> singleParams));
        Assert.NotNull(single);
        Assert.Equal("workflows:{runId}", single.Pattern);
        Assert.False(single.AllowAnonymous);
        Assert.Equal("abc-123", singleParams["runId"]);

        Assert.True(registry.TryMatch("org:acme:tasks:42", out KernChannelRegistration? multi, out IReadOnlyDictionary<string, string> multiParams));
        Assert.NotNull(multi);
        Assert.Equal("org:{orgId}:tasks:{taskId}", multi.Pattern);
        Assert.Equal(2, multiParams.Count);
        Assert.Equal("acme", multiParams["orgId"]);
        Assert.Equal("42", multiParams["taskId"]);

        Assert.False(registry.TryMatch("workflows:abc:extra", out _, out _));
        Assert.False(registry.TryMatch("unknown:channel", out _, out _));
        Assert.False(registry.TryMatch("workflows:", out _, out _));
        Assert.False(registry.TryMatch("org::tasks:42", out _, out _));
        Assert.False(registry.TryMatch(string.Empty, out _, out _));
    }

    [Fact]
    public void Validator_RejectsTrailingNewlineInNames()
    {
        Assert.False(KernRealtimeValidator.IsValidChannelName("tasks:1\n"));
        Assert.False(KernRealtimeValidator.IsValidEventName("task.updated\n"));
        Assert.False(KernRealtimeValidator.IsValidPostgresChannel("kern_realtime\n"));

        KernRealtimeOptions options = new()
        {
            PostgresChannel = "kern_realtime\n",
        };
        _ = options.AddPublicChannel("tasks:1\n");

        KernStartupException exception = Assert.Throws<KernStartupException>(
            () => KernRealtimeValidator.Validate(options));

        Assert.Contains(exception.Errors, static e => e.Contains("PostgresChannel", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("Channels[0]", StringComparison.Ordinal));
    }
}
