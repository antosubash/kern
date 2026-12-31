namespace Kern.Core.Settings;

/// <summary>
/// Pluggable multi-node backing store for global and per-user settings with optimistic concurrency.
/// </summary>
public interface ISettingStore
{
    string DriverName { get; }

    Task EnsureSchemaAsync(CancellationToken cancellationToken = default);

    Task<SettingRecord?> GetAsync(
        string key,
        SettingScope scope,
        string scopeId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SettingRecord>> ListAsync(
        SettingScope? scope = null,
        string? scopeId = null,
        CancellationToken cancellationToken = default);

    Task<SettingWriteResult> SetAsync(
        string key,
        SettingScope scope,
        string scopeId,
        string valueJson,
        bool isEncrypted,
        long? expectedVersion = null,
        string? updatedByHash = null,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteAsync(
        string key,
        SettingScope scope,
        string scopeId,
        CancellationToken cancellationToken = default);
}
