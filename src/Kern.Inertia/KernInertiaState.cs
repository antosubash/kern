using Microsoft.AspNetCore.Http;

namespace Kern.Inertia;

internal sealed class KernInertiaState
{
    public static readonly object HttpContextItemKey = new();
    public static readonly object ValidationErrorsItemKey = new();

    public KernInertiaState(KernInertiaOptions options, KernVite vite, string version)
    {
        Options = options;
        Vite = vite;
        Version = version;
        EncryptHistory = options.EncryptHistory;
    }

    public KernInertiaOptions Options { get; }

    public KernVite Vite { get; }

    public string Version { get; }

    public InertiaProps Shared { get; } = [];

    public bool EncryptHistory { get; set; }

    public bool ClearHistory { get; set; }

    public Dictionary<string, object?>? ValidationErrors { get; set; }

    public static KernInertiaState? TryGet(HttpContext context) =>
        context.Items.TryGetValue(HttpContextItemKey, out object? value)
            ? value as KernInertiaState
            : null;
}
