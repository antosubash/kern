namespace Kern.Core.Settings;

/// <summary>
/// Strongly-typed, multi-node runtime settings service.
/// Compile-time key types enforce scope boundaries and prevent secret settings from being exposed publicly.
/// </summary>
public interface IKernSettings
{
    ValueTask<T> GetAsync<T>(
        GlobalSettingKey<T> key,
        CancellationToken cancellationToken = default);

    ValueTask<T> GetGlobalAsync<T>(
        UserSettingKey<T> key,
        CancellationToken cancellationToken = default);

    ValueTask<T> GetForUserAsync<T>(
        UserSettingKey<T> key,
        string userId,
        CancellationToken cancellationToken = default);

    ValueTask<string?> GetSecretAsync(
        GlobalSecretSettingKey key,
        CancellationToken cancellationToken = default);

    ValueTask<string?> GetSecretForUserAsync(
        UserSecretSettingKey key,
        string userId,
        CancellationToken cancellationToken = default);

    Task<SettingWriteResult> SetGlobalAsync<T>(
        GlobalSettingKey<T> key,
        T value,
        long? expectedVersion = null,
        string? actorId = null,
        CancellationToken cancellationToken = default);

    Task<SettingWriteResult> SetGlobalAsync<T>(
        UserSettingKey<T> key,
        T value,
        long? expectedVersion = null,
        string? actorId = null,
        CancellationToken cancellationToken = default);

    Task<SettingWriteResult> SetForUserAsync<T>(
        UserSettingKey<T> key,
        string userId,
        T value,
        long? expectedVersion = null,
        string? actorId = null,
        CancellationToken cancellationToken = default);

    Task<SettingWriteResult> SetSecretAsync(
        GlobalSecretSettingKey key,
        string value,
        long? expectedVersion = null,
        string? actorId = null,
        CancellationToken cancellationToken = default);

    Task<SettingWriteResult> SetSecretForUserAsync(
        UserSecretSettingKey key,
        string userId,
        string value,
        long? expectedVersion = null,
        string? actorId = null,
        CancellationToken cancellationToken = default);

    Task<bool> ResetGlobalAsync<T>(
        GlobalSettingKey<T> key,
        CancellationToken cancellationToken = default);

    Task<bool> ResetGlobalAsync<T>(
        UserSettingKey<T> key,
        CancellationToken cancellationToken = default);

    Task<bool> ResetForUserAsync<T>(
        UserSettingKey<T> key,
        string userId,
        CancellationToken cancellationToken = default);

    Task<bool> ResetSecretAsync(
        GlobalSecretSettingKey key,
        CancellationToken cancellationToken = default);

    Task<bool> ResetSecretForUserAsync(
        UserSecretSettingKey key,
        string userId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Evaluates all declared settings marked <c>isPublic: true</c> (never secrets) for the optional user.
    /// </summary>
    Task<IReadOnlyDictionary<string, object?>> GetPublicValuesAsync(
        string? userId = null,
        CancellationToken cancellationToken = default);
}
