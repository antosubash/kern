using Kern.Playground.Components.Pages;
using Kern.Playground.Models;
using Kern.Playground.Services;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Kern.Playground.Handlers.Ssr;

public static class SsrHandler
{
    public static async Task<RazorComponentResult<SsrHomePage>> Show(
        ITaskRepository repository,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);

        IReadOnlyList<TaskItem> tasks = await repository.GetAllAsync(cancellationToken);

        return new RazorComponentResult<SsrHomePage>(
            new
            {
                AppName = "Kern Playground",
                Tasks = tasks,
            });
    }
}
