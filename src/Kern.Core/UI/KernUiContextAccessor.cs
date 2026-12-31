using Microsoft.AspNetCore.Http;

namespace Kern.Core.UI;

/// <summary>
/// Default scoped <see cref="IKernUiContextAccessor"/> backed by <see cref="IHttpContextAccessor"/>.
/// </summary>
public sealed class KernUiContextAccessor : IKernUiContextAccessor
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private KernUiContext? _cached;

    public KernUiContextAccessor(IHttpContextAccessor httpContextAccessor)
    {
        ArgumentNullException.ThrowIfNull(httpContextAccessor);
        _httpContextAccessor = httpContextAccessor;
    }

    public KernUiContext Current => _cached ??= KernUiContext.FromHttpContext(_httpContextAccessor.HttpContext);
}
