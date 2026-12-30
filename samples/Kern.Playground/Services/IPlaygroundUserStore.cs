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

    Task<PlaygroundUserRecord?> FindByEmailAsync(
        string email,
        CancellationToken cancellationToken = default);

    Task<bool> MarkEmailVerifiedAsync(
        string userId,
        DateTimeOffset verifiedAt,
        CancellationToken cancellationToken = default);

    Task<bool> UpdatePasswordAsync(
        string userId,
        string newPassword,
        CancellationToken cancellationToken = default);
}
