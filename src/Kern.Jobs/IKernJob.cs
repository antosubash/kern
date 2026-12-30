namespace Kern.Jobs;

/// <summary>
/// Marker interface for serializable background jobs dispatched through <see cref="IKernQueue"/>.
/// </summary>
#pragma warning disable CA1040 // Intentional marker interface constraining IKernQueue and IKernJobHandler<TJob>.
public interface IKernJob
#pragma warning restore CA1040
{
}
