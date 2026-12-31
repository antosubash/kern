namespace Kern.Core.UI;

/// <summary>
/// Provides the scoped <see cref="KernUiContext"/> for the current request or execution scope.
/// </summary>
public interface IKernUiContextAccessor
{
    KernUiContext Current { get; }
}
