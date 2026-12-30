using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;

namespace Kern.Core;

internal static class KernPackageAssetExtensions
{
    public static void UseKernPackageAssets(
        this WebApplication app,
        IReadOnlyDictionary<string, IFileProvider> packageAssets)
    {
        if (packageAssets.Count == 0)
        {
            return;
        }

        IFileProvider webRootProvider = app.Environment.WebRootFileProvider;

        foreach (KeyValuePair<string, IFileProvider> entry in packageAssets)
        {
            string assetNamespace = entry.Key;
            IFileProvider overrideProvider = new SubpathFileProvider(webRootProvider, $"vendor/{assetNamespace}");
            IFileProvider compositeProvider = new CompositeFileProvider(overrideProvider, entry.Value);

            app.UseStaticFiles(new StaticFileOptions
            {
                RequestPath = $"/vendor/{assetNamespace}",
                FileProvider = compositeProvider,
            });
        }
    }

    private sealed class SubpathFileProvider : IFileProvider
    {
        private readonly IFileProvider _inner;
        private readonly string _prefix;

        public SubpathFileProvider(IFileProvider inner, string prefix)
        {
            _inner = inner;
            _prefix = prefix.Trim('/');
        }

        public IDirectoryContents GetDirectoryContents(string subpath)
        {
            string? resolved = Resolve(subpath);
            return resolved is null ? NotFoundDirectoryContents.Singleton : _inner.GetDirectoryContents(resolved);
        }

        public IFileInfo GetFileInfo(string subpath)
        {
            string? resolved = Resolve(subpath);
            return resolved is null ? new NotFoundFileInfo(subpath) : _inner.GetFileInfo(resolved);
        }

        public IChangeToken Watch(string filter)
        {
            string? resolved = Resolve(filter);
            return resolved is null ? NullChangeToken.Singleton : _inner.Watch(resolved);
        }

        private string? Resolve(string subpath)
        {
            if (string.IsNullOrEmpty(subpath))
            {
                return _prefix;
            }

            if (subpath.Contains('\\', StringComparison.Ordinal) || subpath.Contains('\0', StringComparison.Ordinal))
            {
                return null;
            }

            string trimmed = subpath.TrimStart('/');
            if (trimmed.Length == 0)
            {
                return _prefix;
            }

            foreach (string segment in trimmed.Split('/'))
            {
                if (segment is "." or "..")
                {
                    return null;
                }
            }

            return $"{_prefix}/{trimmed}";
        }
    }
}
