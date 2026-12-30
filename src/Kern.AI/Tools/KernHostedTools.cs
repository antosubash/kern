using Microsoft.Extensions.AI;

namespace Kern.AI.Tools;

public static class KernHostedTools
{
    public static HostedMcpServerTool CreateRemoteMcpTool(
        string serverName,
        Uri serverUri,
        IEnumerable<string>? allowedTools = null,
        bool requireApproval = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverName);
        ArgumentNullException.ThrowIfNull(serverUri);

        if (!serverUri.IsAbsoluteUri)
        {
            throw new ArgumentException("MCP server URI must be absolute.", nameof(serverUri));
        }

        bool isHttps = string.Equals(serverUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        bool isLoopbackHttp =
            string.Equals(serverUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            serverUri.IsLoopback;

        if (!isHttps && !isLoopbackHttp)
        {
            throw new ArgumentException(
                "MCP server URI must use HTTPS, or HTTP only for loopback addresses.",
                nameof(serverUri));
        }

        List<string>? validatedAllowedTools = null;
        if (allowedTools is not null)
        {
            validatedAllowedTools = [];
            foreach (string toolName in allowedTools)
            {
                if (string.IsNullOrWhiteSpace(toolName))
                {
                    throw new ArgumentException(
                        "Allowed MCP tool names cannot be null or whitespace.",
                        nameof(allowedTools));
                }

                validatedAllowedTools.Add(toolName.Trim());
            }
        }

        HostedMcpServerTool tool = new(serverName.Trim(), serverUri)
        {
            ApprovalMode = requireApproval
                ? HostedMcpServerToolApprovalMode.AlwaysRequire
                : HostedMcpServerToolApprovalMode.NeverRequire,
        };

        if (validatedAllowedTools is not null)
        {
            tool.AllowedTools = validatedAllowedTools;
        }

        return tool;
    }
}
