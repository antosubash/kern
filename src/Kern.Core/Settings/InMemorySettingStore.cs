namespace Kern.Core.Settings;

/// <summary>
/// Thread-safe in-memory <see cref="ISettingStore"/> fake for unit tests and zero-config local development.
/// </summary>
public sealed class InMemorySettingStore : ISettingStore
{
    private readonly Lock _gate = new();
    private readonly TimeProvider _timeProvider;
    private readonly Dictionary<(string Key, SettingScope Scope, string ScopeId), SettingRecord> _records = [];

    public InMemorySettingStore(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string DriverName => "in-memory";

    public Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task<SettingRecord?> GetAsync(
        string key,
        SettingScope scope,
        string scopeId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        KernSettingsValidation.ValidateKey(key, nameof(key));
        KernSettingsValidation.ValidateScopeId(scope, scopeId, nameof(scopeId));

        lock (_gate)
        {
            return Task.FromResult(_records.TryGetValue((key, scope, scopeId), out SettingRecord? record) ? record : null);
        }
    }

    public Task<IReadOnlyList<SettingRecord>> ListAsync(
        SettingScope? scope = null,
        string? scopeId = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (scope.HasValue && scopeId is not null)
        {
            KernSettingsValidation.ValidateScopeId(scope.Value, scopeId, nameof(scopeId));
        }

        lock (_gate)
        {
            IEnumerable<SettingRecord> query = _records.Values;
            if (scope.HasValue)
            {
                query = query.Where(r => r.Scope == scope.Value);
            }

            if (scopeId is not null)
            {
                query = query.Where(r => string.Equals(r.ScopeId, scopeId, StringComparison.Ordinal));
            }

            IReadOnlyList<SettingRecord> ordered = [.. query
                .OrderBy(static r => r.Key, StringComparer.Ordinal)
                .ThenBy(static r => r.Scope)
                .ThenBy(static r => r.ScopeId, StringComparer.Ordinal)];
            return Task.FromResult(ordered);
        }
    }

    public Task<SettingWriteResult> SetAsync(
        string key,
        SettingScope scope,
        string scopeId,
        string valueJson,
        bool isEncrypted,
        long? expectedVersion = null,
        string? updatedByHash = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        KernSettingsValidation.ValidateKey(key, nameof(key));
        KernSettingsValidation.ValidateScopeId(scope, scopeId, nameof(scopeId));

        if (!KernSettingsValidation.TryValidateValueJson(valueJson, out string? sizeError))
        {
            throw new ArgumentException(sizeError, nameof(valueJson));
        }

        if (expectedVersion is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(expectedVersion), expectedVersion, "Expected version must be non-negative.");
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        lock (_gate)
        {
            (string, SettingScope, string) composite = (key, scope, scopeId);
            bool exists = _records.TryGetValue(composite, out SettingRecord? existing);
            long currentVersion = exists ? existing!.Version : 0;

            if (expectedVersion.HasValue && expectedVersion.Value != currentVersion)
            {
                return Task.FromResult(new SettingWriteResult(
                    SettingWriteStatus.Conflict,
                    currentVersion,
                    "Setting was modified concurrently."));
            }

            long nextVersion = currentVersion + 1;
            _records[composite] = new SettingRecord(
                key,
                scope,
                scopeId,
                valueJson,
                isEncrypted,
                nextVersion,
                now,
                updatedByHash);

            return Task.FromResult(new SettingWriteResult(SettingWriteStatus.Saved, nextVersion));
        }
    }

    public Task<bool> DeleteAsync(
        string key,
        SettingScope scope,
        string scopeId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        KernSettingsValidation.ValidateKey(key, nameof(key));
        KernSettingsValidation.ValidateScopeId(scope, scopeId, nameof(scopeId));

        lock (_gate)
        {
            return Task.FromResult(_records.Remove((key, scope, scopeId)));
        }
    }
}
