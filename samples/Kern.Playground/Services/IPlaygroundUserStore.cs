using Kern.Playground.Models;

namespace Kern.Playground.Services;

public interface IPlaygroundUserStore
{
    Task<PlaygroundUserRecord?> ValidateCredentialsAsync(
        string email,
        string password,
        CancellationToken cancellationToken = default);

    Task<PlaygroundUserRecord?> FindByIdAsync(
        string userId,
        CancellationToken cancellationToken = default);
}
