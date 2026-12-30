using Kern.AI;
using Kern.AI.Stores;
using Kern.AI.Tools;
using Kern.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol.Client;
using Spectre.Console.Testing;

namespace Kern.Tests;

public sealed class AIValidationAndCliTests
{
    private const string _secretPassword = "s3cr3t-pw!";
    private const string _secretQueryToken = "s3cr3t-endpoint-query-token";
    private const string _secretHeaderValue = "Bearer s3cr3t-mcp-header-val";
    private const string _secretStateSentinel = "SECRET_AGENT_STATE_MARKER_4429";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly string[] _agentsArgs = ["ai:agents"];
    private static readonly string[] _toolsArgs = ["ai:tools"];
    private static readonly string[] _sessionsArgs = ["ai:sessions"];
    private static readonly string[] _sessionsFilterArgs = ["ai:sessions", "--agent", "agent.alpha", "--limit", "1"];
    private static readonly string[] _sessionsEqualsArgs = ["ai:sessions", "--agent=agent.alpha", "--limit=2"];
    private static readonly string[] _blankToolList = ["ok_tool", "   "];
    private static readonly string[] _emptyToolName = [""];

    [Fact]
    public void Validator_CollectsAllStartupErrorsWithoutLeakingSecrets()
    {
        KernAIOptions options = new()
        {
            PostgresConnectionString = $"Host=127.0.0.1;Password={_secretPassword};InvalidSyntaxNoEquals",
            MaxApprovalRounds = 0,
            DefaultApprovalTimeout = TimeSpan.Zero,
        };

        options.RegisterAgent("", static _ => throw new NotSupportedException());
        options.RegisterAgent("Bad Agent", null!);
        options.RegisterAgent("dup.agent", static _ => throw new NotSupportedException());
        options.RegisterAgent("dup.agent", static _ => throw new NotSupportedException());

        options.AddMcpServer("Bad Server", mcp =>
        {
            mcp.AllowTools(_emptyToolName);
        });
        options.AddMcpServer("dup.mcp", mcp =>
        {
            mcp.Endpoint = new Uri($"http://example.com/mcp?token={_secretQueryToken}");
            mcp.Command = "npx";
            mcp.TransportFactory = static _ => throw new NotSupportedException();
            mcp.Headers["Authorization"] = _secretHeaderValue;
            mcp.Headers["   "] = "ignored";
            mcp.Headers["X-Empty"] = "   ";
            mcp.AllowTools(_blankToolList);
            mcp.AutoApprovedTools.Add("   ");
        });
        options.AddMcpServer("dup.mcp", mcp =>
        {
            mcp.Command = "node";
            mcp.Headers["X-Api-Key"] = _secretHeaderValue;
        });

        KernStartupException exception = Assert.Throws<KernStartupException>(
            () => KernAIValidator.Validate(options));

        Assert.Contains(exception.Errors, static e => e.Contains("ConnectionString is not a valid Npgsql connection string", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("MaxApprovalRounds", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("DefaultApprovalTimeout", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("Agents[0].Name", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("Agents[1].Name", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("Agents[1].Factory", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("Agents[3].Name", StringComparison.Ordinal) && e.Contains("already registered", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("McpServers[0].Name", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("McpServers[0]", StringComparison.Ordinal) && e.Contains("exactly one transport", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("McpServers[1]", StringComparison.Ordinal) && e.Contains("exactly one transport", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("McpServers[1]", StringComparison.Ordinal) && e.Contains("Endpoint", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("McpServers[1]", StringComparison.Ordinal) && e.Contains("header names", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("McpServers[1]", StringComparison.Ordinal) && e.Contains("header values", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("McpServers[1]", StringComparison.Ordinal) && e.Contains("AllowedTools", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("McpServers[1]", StringComparison.Ordinal) && e.Contains("AutoApprovedTools", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("McpServers[2]", StringComparison.Ordinal) && e.Contains("already registered", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("McpServers[2]", StringComparison.Ordinal) && e.Contains("Headers can only be configured", StringComparison.Ordinal));

        Assert.DoesNotContain(_secretPassword, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_secretQueryToken, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_secretHeaderValue, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(exception.Errors, static e => e.Contains(_secretPassword, StringComparison.Ordinal));
        Assert.DoesNotContain(exception.Errors, static e => e.Contains(_secretQueryToken, StringComparison.Ordinal));
        Assert.DoesNotContain(exception.Errors, static e => e.Contains(_secretHeaderValue, StringComparison.Ordinal));
    }

    [Fact]
    public void Validator_RejectsUpperBoundsWhitespaceConnectionStringAndRelativeEndpoint()
    {
        KernAIOptions options = new()
        {
            PostgresConnectionString = "   ",
            MaxApprovalRounds = 65,
            DefaultApprovalTimeout = TimeSpan.FromSeconds(-5),
        };

        options.AddMcpServer("rel-server", mcp =>
        {
            mcp.Endpoint = new Uri("/mcp", UriKind.Relative);
        });

        options.AddMcpServer("stdio-args", mcp =>
        {
            mcp.TransportFactory = static _ => NoOpTransport();
            mcp.Arguments.Add("--flag");
        });

        KernStartupException exception = Assert.Throws<KernStartupException>(
            () => KernAIValidator.Validate(options));

        Assert.Contains(exception.Errors, static e => e.Contains("PostgresConnectionString", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("MaxApprovalRounds", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("DefaultApprovalTimeout", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("rel-server", StringComparison.Ordinal) && e.Contains("Endpoint", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("stdio-args", StringComparison.Ordinal) && e.Contains("Arguments", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AgentsCommand_ListsAgentsAndMcpDescriptorsWithoutSecrets()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider clock = new(_fixedNow);

        using (TestConsole emptyConsole = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(
                _agentsArgs,
                CreateCommandOptions(clock, emptyConsole, configureAI: static _ => { }),
                ct);

            Assert.Equal(0, exitCode);
            Assert.Contains("No AI agents registered.", emptyConsole.Output, StringComparison.Ordinal);
            Assert.Contains("No MCP servers registered.", emptyConsole.Output, StringComparison.Ordinal);
        }

        using (TestConsole populatedConsole = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(
                _agentsArgs,
                CreateCommandOptions(clock, populatedConsole, ai =>
                {
                    ai.RegisterAgent("support.agent", static _ => throw new NotSupportedException());
                    ai.AddMcpServer("docs-mcp", mcp =>
                    {
                        mcp.Endpoint = new Uri($"https://mcp.example.com/v1?token={_secretQueryToken}");
                        mcp.Headers["Authorization"] = _secretHeaderValue;
                        mcp.AllowTools("search", "read");
                    });
                }),
                ct);

            Assert.Equal(0, exitCode);
            Assert.Contains("support.agent", populatedConsole.Output, StringComparison.Ordinal);
            Assert.Contains("docs-mcp", populatedConsole.Output, StringComparison.Ordinal);
            Assert.Contains("http", populatedConsole.Output, StringComparison.Ordinal);
            Assert.Contains("Yes", populatedConsole.Output, StringComparison.Ordinal);
            Assert.Contains("2", populatedConsole.Output, StringComparison.Ordinal);
            Assert.DoesNotContain(_secretHeaderValue, populatedConsole.Output, StringComparison.Ordinal);
            Assert.DoesNotContain(_secretQueryToken, populatedConsole.Output, StringComparison.Ordinal);
        }

        using (TestConsole badArgsConsole = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(
                ["ai:agents", "--unknown"],
                CreateCommandOptions(clock, badArgsConsole, static _ => { }),
                ct);

            Assert.Equal(1, exitCode);
        }
    }

    [Fact]
    public async Task ToolsCommand_ListsAllBuiltInToolsAndRejectsUnknownArgs()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider clock = new(_fixedNow);

        using (TestConsole console = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(
                _toolsArgs,
                CreateCommandOptions(clock, console, static _ => { }),
                ct);

            Assert.Equal(0, exitCode);
            foreach (KernBuiltInToolDescriptor descriptor in KernFrameworkTools.DescribeBuiltInTools())
            {
                Assert.Contains(descriptor.Name, console.Output, StringComparison.Ordinal);
                Assert.Contains(descriptor.Subsystem, console.Output, StringComparison.Ordinal);
            }
        }

        using (TestConsole badArgsConsole = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(
                ["ai:tools", "extra"],
                CreateCommandOptions(clock, badArgsConsole, static _ => { }),
                ct);

            Assert.Equal(1, exitCode);
        }
    }

    [Fact]
    public async Task ToolsCommand_At80Columns_DoesNotWrapToolNames()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider clock = new(_fixedNow);

        using TestConsole console = new();
        console.Width(80);

        int exitCode = await KernApp.RunAsync(
            _toolsArgs,
            CreateCommandOptions(clock, console, static _ => { }),
            ct);

        Assert.Equal(0, exitCode);
        foreach (KernBuiltInToolDescriptor descriptor in KernFrameworkTools.DescribeBuiltInTools())
        {
            Assert.Contains(descriptor.Name, console.Output, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task SessionsCommand_FiltersAndNeverLeaksStateJson()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider clock = new(_fixedNow);
        InMemoryAgentSessionStore store = new(clock);

        using (TestConsole emptyConsole = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(
                _sessionsArgs,
                CreateCommandOptions(clock, emptyConsole, static _ => { }, store),
                ct);

            Assert.Equal(0, exitCode);
            Assert.Contains("No AI sessions found.", emptyConsole.Output, StringComparison.Ordinal);
        }

        Assert.True((await store.SaveAsync("sess-alpha-1", "agent.alpha", $"{{\"secret\":\"{_secretStateSentinel}\"}}", 0, ct)).Saved);
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.True((await store.SaveAsync("sess-beta-1", "agent.beta", $"{{\"secret\":\"{_secretStateSentinel}\"}}", 0, ct)).Saved);
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.True((await store.SaveAsync("sess-alpha-2", "agent.alpha", $"{{\"secret\":\"{_secretStateSentinel}\"}}", 0, ct)).Saved);

        using (TestConsole filteredConsole = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(
                _sessionsFilterArgs,
                CreateCommandOptions(clock, filteredConsole, static _ => { }, store),
                ct);

            Assert.Equal(0, exitCode);
            Assert.Contains("sess-alpha-2", filteredConsole.Output, StringComparison.Ordinal);
            Assert.DoesNotContain("sess-alpha-1", filteredConsole.Output, StringComparison.Ordinal);
            Assert.DoesNotContain("sess-beta-1", filteredConsole.Output, StringComparison.Ordinal);
            Assert.DoesNotContain(_secretStateSentinel, filteredConsole.Output, StringComparison.Ordinal);
        }

        using (TestConsole equalsConsole = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(
                _sessionsEqualsArgs,
                CreateCommandOptions(clock, equalsConsole, static _ => { }, store),
                ct);

            Assert.Equal(0, exitCode);
            Assert.Contains("sess-alpha-2", equalsConsole.Output, StringComparison.Ordinal);
            Assert.Contains("sess-alpha-1", equalsConsole.Output, StringComparison.Ordinal);
            Assert.DoesNotContain("sess-beta-1", equalsConsole.Output, StringComparison.Ordinal);
            Assert.DoesNotContain(_secretStateSentinel, equalsConsole.Output, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("--limit", "0")]
    [InlineData("--limit", "501")]
    [InlineData("--limit", "abc")]
    [InlineData("--limit", null)]
    [InlineData("--agent", "Bad Agent")]
    [InlineData("--agent", null)]
    [InlineData("--unknown", null)]
    public async Task SessionsCommand_InvalidArguments_ExitOne(string arg1, string? arg2)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider clock = new(_fixedNow);
        List<string> args = ["ai:sessions", arg1];
        if (arg2 is not null)
        {
            args.Add(arg2);
        }

        using TestConsole console = CreateConsole();
        int exitCode = await KernApp.RunAsync(
            [.. args],
            CreateCommandOptions(clock, console, static _ => { }),
            ct);

        Assert.Equal(1, exitCode);
    }

    private static KernOptions CreateCommandOptions(
        TimeProvider timeProvider,
        TestConsole console,
        Action<KernAIOptions> configureAI,
        IAgentSessionStore? store = null)
    {
        KernOptions options = new()
        {
            AppName = "Kern AI Validation Tests",
            HealthPath = "/up",
            EnableStaticAssets = false,
            Console = console,
            ConfigureServices = services =>
            {
                services.AddSingleton(timeProvider);
                services.AddKernAI(configureAI);
                if (store is not null)
                {
                    services.AddSingleton(store);
                }
            },
        };

        options.AddKernAICommands();
        return options;
    }

    private static TestConsole CreateConsole()
    {
        TestConsole console = new();
        console.Width(200);
        return console;
    }

    private static IClientTransport NoOpTransport() => throw new NotSupportedException();
}
