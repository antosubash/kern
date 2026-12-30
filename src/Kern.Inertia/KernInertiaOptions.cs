using Microsoft.AspNetCore.Http;

namespace Kern.Inertia;

public sealed class KernInertiaOptions
{
    public string RootView { get; set; } = "app";

    public string? RootTemplate { get; set; }

    public string RootId { get; set; } = "app";

    public string DefaultTitle { get; set; } = "Kern";

    public bool EncryptHistory { get; set; }

    public bool UseVite { get; set; } = true;

    public string RealtimeHubPath { get; set; } = "/_kern/realtime";

    public KernViteOptions Vite { get; } = new();

    public Func<HttpContext, CancellationToken, Task<InertiaProps>>? Share { get; set; }

    public Func<HttpContext, string>? Version { get; set; }

    public Func<HttpContext, string>? HeadTags { get; set; }
}
