using Microsoft.Extensions.Hosting;

namespace Kern.Core.Commands;

internal sealed class ServeCommand : IKernCommand
{
    public string Name => "serve";

    public string Description => "Start the HTTP web server";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        await HostingAbstractionsHostExtensions.RunAsync(context.App, cancellationToken);
        return 0;
    }
}
