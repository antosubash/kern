using Microsoft.AspNetCore.Identity;

namespace Kern.Auth;

/// <summary>
/// Internal adapter bridging ASP.NET Core 11's <see cref="IUserPasskeyStore{TUser}"/>
/// and <see cref="PasskeyHandler{TUser}"/> directly onto Kern's <see cref="IPasskeyStore"/>.
/// </summary>
internal sealed class KernIdentityPasskeyStore : IUserPasskeyStore<KernPasskeyUser>
{
    private readonly IPasskeyStore _passkeyStore;

    public KernIdentityPasskeyStore(IPasskeyStore passkeyStore)
    {
        ArgumentNullException.ThrowIfNull(passkeyStore);
        _passkeyStore = passkeyStore;
    }

    public Task<string> GetUserIdAsync(KernPasskeyUser user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(user.Id);
    }

    public Task<string?> GetUserNameAsync(KernPasskeyUser user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<string?>(user.UserName);
    }

    public Task SetUserNameAsync(KernPasskeyUser user, string? userName, CancellationToken cancellationToken) =>
        throw new NotSupportedException("KernIdentityPasskeyStore is read-only for user records.");

    public Task<string?> GetNormalizedUserNameAsync(KernPasskeyUser user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<string?>(user.UserName.ToUpperInvariant());
    }

    public Task SetNormalizedUserNameAsync(KernPasskeyUser user, string? normalizedName, CancellationToken cancellationToken) =>
        throw new NotSupportedException("KernIdentityPasskeyStore is read-only for user records.");

    public Task<IdentityResult> CreateAsync(KernPasskeyUser user, CancellationToken cancellationToken) =>
        throw new NotSupportedException("KernIdentityPasskeyStore does not create user records.");

    public Task<IdentityResult> UpdateAsync(KernPasskeyUser user, CancellationToken cancellationToken) =>
        throw new NotSupportedException("KernIdentityPasskeyStore does not update user records.");

    public Task<IdentityResult> DeleteAsync(KernPasskeyUser user, CancellationToken cancellationToken) =>
        throw new NotSupportedException("KernIdentityPasskeyStore does not delete user records.");

    public Task<KernPasskeyUser?> FindByIdAsync(string userId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Task.FromResult<KernPasskeyUser?>(null);
        }

        return Task.FromResult<KernPasskeyUser?>(new KernPasskeyUser(userId, userId, userId));
    }

    public Task<KernPasskeyUser?> FindByNameAsync(string normalizedUserName, CancellationToken cancellationToken) =>
        FindByIdAsync(normalizedUserName, cancellationToken);

    public async Task AddOrUpdatePasskeyAsync(
        KernPasskeyUser user,
        UserPasskeyInfo passkey,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(passkey);
        await _passkeyStore.AddOrUpdateAsync(user.Id, passkey, cancellationToken);
    }

    public Task<IList<UserPasskeyInfo>> GetPasskeysAsync(
        KernPasskeyUser user,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        return GetPasskeysInternalAsync(user.Id, cancellationToken);
    }

    public async Task<KernPasskeyUser?> FindByPasskeyIdAsync(
        byte[] credentialId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(credentialId);
        StoredPasskey? stored = await _passkeyStore.FindByCredentialIdAsync(credentialId, cancellationToken);
        return stored is null
            ? null
            : new KernPasskeyUser(stored.UserId, stored.UserId, stored.UserId);
    }

    public Task<UserPasskeyInfo?> FindPasskeyAsync(
        KernPasskeyUser user,
        byte[] credentialId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(credentialId);
        return _passkeyStore.FindAsync(user.Id, credentialId, cancellationToken);
    }

    public async Task RemovePasskeyAsync(
        KernPasskeyUser user,
        byte[] credentialId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(credentialId);
        _ = await _passkeyStore.RemoveAsync(user.Id, credentialId, cancellationToken);
    }

    public void Dispose()
    {
    }

    private async Task<IList<UserPasskeyInfo>> GetPasskeysInternalAsync(
        string userId,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<UserPasskeyInfo> passkeys = await _passkeyStore.GetByUserIdAsync(userId, cancellationToken);
        return [.. passkeys];
    }
}
