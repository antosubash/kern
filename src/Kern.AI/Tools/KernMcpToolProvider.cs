using System.Collections.Frozen;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;

namespace Kern.AI.Tools;

public sealed class KernMcpToolProvider : IKernMcpToolProvider
{
    private const string _httpClientName = "Kern.AI.Mcp";

    private readonly FrozenDictionary<string, KernMcpServerOptions> _servers;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IServiceProvider _services;
    private readonly ILoggerFactory? _loggerFactory;

    public KernMcpToolProvider(
        KernAIOptions options,
        IHttpClientFactory httpClientFactory,
        IServiceProvider services,
        ILoggerFactory? loggerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentNullException.ThrowIfNull(services);

        Dictionary<string, KernMcpServerOptions> servers = new(StringComparer.Ordinal);
        List<KernMcpServerDescriptor> descriptors = new(options.McpServers.Count);

        foreach (KernMcpServerOptions server in options.McpServers)
        {
            ArgumentNullException.ThrowIfNull(server);
            ArgumentException.ThrowIfNullOrWhiteSpace(server.Name);

            string transportKind = server.TransportFactory is not null
                ? "custom"
                : server.Endpoint is not null
                    ? "http"
                    : server.Command is not null
                        ? "stdio"
                        : throw new InvalidOperationException(
                            $"MCP server '{server.Name}' must configure Endpoint, Command, or TransportFactory.");

            if (!servers.TryAdd(server.Name, server))
            {
                throw new InvalidOperationException($"Duplicate MCP server registration '{server.Name}'.");
            }

            descriptors.Add(new KernMcpServerDescriptor(
                server.Name,
                transportKind,
                server.RequireApproval,
                server.AllowedTools?.Count));
        }

        _servers = servers.ToFrozenDictionary(StringComparer.Ordinal);
        _httpClientFactory = httpClientFactory;
        _services = services;
        _loggerFactory = loggerFactory;
        RegisteredServers = descriptors.AsReadOnly();
    }

    public IReadOnlyList<KernMcpServerDescriptor> RegisteredServers { get; }

    public async Task<KernMcpToolSession> ConnectAsync(string serverName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverName);

        if (!_servers.TryGetValue(serverName, out KernMcpServerOptions? server))
        {
            throw new InvalidOperationException($"MCP server '{serverName}' is not registered.");
        }

        IClientTransport transport = CreateTransport(server);
        McpClient client;

        try
        {
            client = await McpClient.CreateAsync(
                transport,
                clientOptions: null,
                loggerFactory: _loggerFactory,
                cancellationToken: cancellationToken);
        }
        catch
        {
            switch (transport)
            {
                case IAsyncDisposable asyncDisposable:
                    await asyncDisposable.DisposeAsync();
                    break;
                case IDisposable disposable:
                    disposable.Dispose();
                    break;
            }

            throw;
        }

        try
        {
            IList<McpClientTool> discoveredTools = await client.ListToolsAsync(
                options: null,
                cancellationToken: cancellationToken);

            List<AITool> exposedTools = new(discoveredTools.Count);
            foreach (McpClientTool tool in discoveredTools)
            {
                if (server.AllowedTools is not null && !server.AllowedTools.Contains(tool.Name))
                {
                    continue;
                }

                bool requireApproval = server.RequireApproval && !server.AutoApprovedTools.Contains(tool.Name);
                exposedTools.Add(requireApproval ? new ApprovalRequiredAIFunction(tool) : tool);
            }

            return new KernMcpToolSession(server.Name, client, exposedTools.AsReadOnly());
        }
        catch
        {
            await client.DisposeAsync();
            throw;
        }
    }

    private IClientTransport CreateTransport(KernMcpServerOptions server)
    {
        if (server.TransportFactory is not null)
        {
            return server.TransportFactory(_services)
                ?? throw new InvalidOperationException(
                    $"MCP server '{server.Name}' TransportFactory returned null.");
        }

        if (server.Endpoint is not null)
        {
            HttpClientTransportOptions transportOptions = new()
            {
                Endpoint = server.Endpoint,
                Name = server.Name,
                AdditionalHeaders = server.Headers.Count > 0
                    ? new Dictionary<string, string>(server.Headers, StringComparer.OrdinalIgnoreCase)
                    : null,
            };

            HttpClient httpClient = _httpClientFactory.CreateClient(_httpClientName);
            return new HttpClientTransport(transportOptions, httpClient, _loggerFactory, ownsHttpClient: true);
        }

        if (server.Command is not null)
        {
            StdioClientTransportOptions transportOptions = new()
            {
                Name = server.Name,
                Command = server.Command,
                Arguments = [.. server.Arguments],
            };

            return new StdioClientTransport(transportOptions, _loggerFactory);
        }

        throw new InvalidOperationException(
            $"MCP server '{server.Name}' must configure Endpoint, Command, or TransportFactory.");
    }
}
