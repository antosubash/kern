using Kern.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.FileProviders;

namespace Kern.Tests;

internal static class PlaygroundStaticFilesHelper
{
    internal static void ConfigurePlaygroundStaticFiles(KernOptions options)
    {
        string playgroundRoot = FindPlaygroundDirectory();
        string playgroundWwwRoot = Path.Combine(playgroundRoot, "wwwroot");

        options.ConfigureBuilder += builder =>
        {
            builder.Environment.ContentRootPath = playgroundRoot;
            builder.Environment.WebRootPath = playgroundWwwRoot;
            builder.Environment.WebRootFileProvider = new PhysicalFileProvider(playgroundWwwRoot);
        };
        options.ConfigureMiddleware += static app => app.UseStaticFiles();
    }

    private static string FindPlaygroundDirectory()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "samples", "Kern.Playground");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate samples/Kern.Playground from test output directory.");
    }
}
