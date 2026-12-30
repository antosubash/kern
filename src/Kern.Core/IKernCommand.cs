namespace Kern.Core;

public interface IKernCommand
{
    string Name { get; }

    string Description { get; }

    Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken);
}
