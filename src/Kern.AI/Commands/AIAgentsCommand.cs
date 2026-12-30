using System.Globalization;
using Kern.AI.Tools;
using Kern.Core;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.AI.Commands;

public sealed class AIAgentsCommand : IKernCommand
{
    public string Name => "ai:agents";

    public string Description => "List registered AI agents and MCP servers";

    public Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (context.Arguments.Count > 0)
        {
            context.Console.MarkupLine($"[red]{Markup.Escape($"Unknown option or argument '{context.Arguments[0]}'.")}[/]");
            return Task.FromResult(1);
        }

        IKernAgentRegistry registry = context.App.Services.GetRequiredService<IKernAgentRegistry>();
        IKernMcpToolProvider mcpProvider = context.App.Services.GetRequiredService<IKernMcpToolProvider>();

        if (registry.RegisteredAgents.Count == 0)
        {
            context.Console.MarkupLine("[grey]No AI agents registered.[/]");
        }
        else
        {
            Table agentTable = new Table()
                .Border(TableBorder.Rounded)
                .AddColumn("Agent");

            foreach (string agentName in registry.RegisteredAgents)
            {
                agentTable.AddRow(Markup.Escape(agentName));
            }

            context.Console.Write(agentTable);
        }

        if (mcpProvider.RegisteredServers.Count == 0)
        {
            context.Console.MarkupLine("[grey]No MCP servers registered.[/]");
            return Task.FromResult(0);
        }

        Table serverTable = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("MCP Server")
            .AddColumn("Transport")
            .AddColumn("Require Approval")
            .AddColumn("Allowed Tools");

        foreach (KernMcpServerDescriptor server in mcpProvider.RegisteredServers)
        {
            string allowedTools = server.AllowedToolCount?.ToString(CultureInfo.InvariantCulture) ?? "All";
            serverTable.AddRow(
                Markup.Escape(server.Name),
                Markup.Escape(server.TransportKind),
                server.RequireApproval ? "Yes" : "No",
                Markup.Escape(allowedTools));
        }

        context.Console.Write(serverTable);
        return Task.FromResult(0);
    }
}
