using Kern.Playground.Components.Pages;
using Kern.Playground.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Kern.Playground.Handlers.Ssr;

public static class SsrHandler
{
    public static RazorComponentResult<SsrHomePage> Show(PlaygroundTaskStore store)
    {
        ArgumentNullException.ThrowIfNull(store);

        return new RazorComponentResult<SsrHomePage>(
            new
            {
                AppName = "Kern Playground",
                Tasks = store.GetAll(),
            });
    }
}
