using System.Diagnostics;
using System.Text.Json;
using Kern.Core.Diagnostics;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Hybrid;

namespace Kern.Core.Settings;

/// <summary>
/// Multi-node settings service backed by <see cref="ISettingStore"/>, read-through <see cref="HybridCache"/>,
/// and <see cref="IDataProtectionProvider"/> encryption for secret settings (Rules 9, 11, 13 &amp; 14).
/// </summary>
public sealed class KernSettingsService : IKernSettings
{
    private readonly ISettingStore _store;
    private readonly KernSettingsOptions _options;
    private readonly IDataProtector _secretProtector;
    private readonly HybridCache? _cache;

    public KernSettingsService(
        ISettingStore store,
        KernSettingsOptions options,
        IDataProtectionProvider dataProtectionProvider,
        HybridCache? cache = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(dataProtectionProvider);

        _store = store;
        _options = options;
        _secretProtector = dataProtectionProvider.CreateProtector(KernSettingsConstants.SecretProtectionPurpose);
        _cache = cache;
    }

    public async ValueTask<T> GetAsync<T>(
        GlobalSettingKey<T> key,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        EnsureDeclared(key, nameof(key));

        SettingRecord? record = await GetRecordCachedAsync(key.Key, SettingScope.Global, string.Empty, cancellationToken);
        RecordOperation(key.Key, SettingScope.Global, "get", record is not null ? "hit" : "default");
        return record is null
            ? key.DefaultValue
            : DeserializeOrDefault(record.ValueJson, key.DefaultValue);
    }

    public async ValueTask<T> GetGlobalAsync<T>(
        UserSettingKey<T> key,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        EnsureDeclared(key, nameof(key));

        SettingRecord? record = await GetRecordCachedAsync(key.Key, SettingScope.Global, string.Empty, cancellationToken);
        RecordOperation(key.Key, SettingScope.Global, "get", record is not null ? "hit" : "default");
        return record is null
            ? key.DefaultValue
            : DeserializeOrDefault(record.ValueJson, key.DefaultValue);
    }

    public async ValueTask<T> GetForUserAsync<T>(
        UserSettingKey<T> key,
        string userId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        EnsureDeclared(key, nameof(key));
        KernSettingsValidation.ValidateScopeId(SettingScope.User, userId, nameof(userId));

        SettingRecord? userRecord = await GetRecordCachedAsync(key.Key, SettingScope.User, userId, cancellationToken);
        if (userRecord is not null)
        {
            RecordOperation(key.Key, SettingScope.User, "get", "user_hit");
            return DeserializeOrDefault(userRecord.ValueJson, key.DefaultValue);
        }

        SettingRecord? globalRecord = await GetRecordCachedAsync(key.Key, SettingScope.Global, string.Empty, cancellationToken);
        RecordOperation(key.Key, SettingScope.User, "get", globalRecord is not null ? "global_hit" : "default");
        return globalRecord is null
            ? key.DefaultValue
            : DeserializeOrDefault(globalRecord.ValueJson, key.DefaultValue);
    }

    public async ValueTask<string?> GetSecretAsync(
        GlobalSecretSettingKey key,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        EnsureDeclared(key, nameof(key));

        SettingRecord? record = await GetRecordCachedAsync(key.Key, SettingScope.Global, string.Empty, cancellationToken);
        RecordOperation(key.Key, SettingScope.Global, "get_secret", record is not null ? "hit" : "missing");
        return record is null ? null : DecryptSecretRecord(record);
    }

    public async ValueTask<string?> GetSecretForUserAsync(
        UserSecretSettingKey key,
        string userId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        EnsureDeclared(key, nameof(key));
        KernSettingsValidation.ValidateScopeId(SettingScope.User, userId, nameof(userId));

        SettingRecord? userRecord = await GetRecordCachedAsync(key.Key, SettingScope.User, userId, cancellationToken);
        if (userRecord is not null)
        {
            RecordOperation(key.Key, SettingScope.User, "get_secret", "user_hit");
            return DecryptSecretRecord(userRecord);
        }

        SettingRecord? globalRecord = await GetRecordCachedAsync(key.Key, SettingScope.Global, string.Empty, cancellationToken);
        RecordOperation(key.Key, SettingScope.User, "get_secret", globalRecord is not null ? "global_hit" : "missing");
        return globalRecord is null ? null : DecryptSecretRecord(globalRecord);
    }

    public Task<SettingWriteResult> SetGlobalAsync<T>(
        GlobalSettingKey<T> key,
        T value,
        long? expectedVersion = null,
        string? actorId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        EnsureDeclared(key, nameof(key));
        return WriteNonSecretAsync(key.Key, SettingScope.Global, string.Empty, value, key.Validate, expectedVersion, actorId, cancellationToken);
    }

    public Task<SettingWriteResult> SetGlobalAsync<T>(
        UserSettingKey<T> key,
        T value,
        long? expectedVersion = null,
        string? actorId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        EnsureDeclared(key, nameof(key));
        return WriteNonSecretAsync(key.Key, SettingScope.Global, string.Empty, value, key.Validate, expectedVersion, actorId, cancellationToken);
    }

    public Task<SettingWriteResult> SetForUserAsync<T>(
        UserSettingKey<T> key,
        string userId,
        T value,
        long? expectedVersion = null,
        string? actorId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        EnsureDeclared(key, nameof(key));
        KernSettingsValidation.ValidateScopeId(SettingScope.User, userId, nameof(userId));
        return WriteNonSecretAsync(key.Key, SettingScope.User, userId, value, key.Validate, expectedVersion, actorId, cancellationToken);
    }

    public Task<SettingWriteResult> SetSecretAsync(
        GlobalSecretSettingKey key,
        string value,
        long? expectedVersion = null,
        string? actorId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        EnsureDeclared(key, nameof(key));
        return WriteSecretAsync(key.Key, SettingScope.Global, string.Empty, value, key.Validate, expectedVersion, actorId, cancellationToken);
    }

    public Task<SettingWriteResult> SetSecretForUserAsync(
        UserSecretSettingKey key,
        string userId,
        string value,
        long? expectedVersion = null,
        string? actorId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        EnsureDeclared(key, nameof(key));
        KernSettingsValidation.ValidateScopeId(SettingScope.User, userId, nameof(userId));
        return WriteSecretAsync(key.Key, SettingScope.User, userId, value, key.Validate, expectedVersion, actorId, cancellationToken);
    }

    public Task<bool> ResetGlobalAsync<T>(GlobalSettingKey<T> key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        EnsureDeclared(key, nameof(key));
        return DeleteRecordAsync(key.Key, SettingScope.Global, string.Empty, cancellationToken);
    }

    public Task<bool> ResetGlobalAsync<T>(UserSettingKey<T> key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        EnsureDeclared(key, nameof(key));
        return DeleteRecordAsync(key.Key, SettingScope.Global, string.Empty, cancellationToken);
    }

    public Task<bool> ResetForUserAsync<T>(UserSettingKey<T> key, string userId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        EnsureDeclared(key, nameof(key));
        KernSettingsValidation.ValidateScopeId(SettingScope.User, userId, nameof(userId));
        return DeleteRecordAsync(key.Key, SettingScope.User, userId, cancellationToken);
    }

    public Task<bool> ResetSecretAsync(GlobalSecretSettingKey key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        EnsureDeclared(key, nameof(key));
        return DeleteRecordAsync(key.Key, SettingScope.Global, string.Empty, cancellationToken);
    }

    public Task<bool> ResetSecretForUserAsync(UserSecretSettingKey key, string userId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        EnsureDeclared(key, nameof(key));
        KernSettingsValidation.ValidateScopeId(SettingScope.User, userId, nameof(userId));
        return DeleteRecordAsync(key.Key, SettingScope.User, userId, cancellationToken);
    }

    public async Task<IReadOnlyDictionary<string, object?>> GetPublicValuesAsync(
        string? userId = null,
        CancellationToken cancellationToken = default)
    {
        bool hasUser = !string.IsNullOrWhiteSpace(userId);
        if (hasUser)
        {
            KernSettingsValidation.ValidateScopeId(SettingScope.User, userId!, nameof(userId));
        }

        Dictionary<string, object?> result = new(StringComparer.Ordinal);
        foreach ((string keyName, ISettingKey definition) in _options.DeclaredSettings.OrderBy(static p => p.Key, StringComparer.Ordinal))
        {
            if (!definition.IsPublic || definition.IsSecret)
            {
                continue;
            }

            SettingRecord? record = null;
            if (hasUser && definition.Scopes.HasFlag(SettingScopes.User))
            {
                record = await GetRecordCachedAsync(keyName, SettingScope.User, userId!, cancellationToken);
            }

            record ??= await GetRecordCachedAsync(keyName, SettingScope.Global, string.Empty, cancellationToken);
            string json = record is not null ? record.ValueJson : definition.SerializeDefaultJson();
            result[keyName] = definition.DeserializeJson(json);
        }

        return result;
    }

    /// <summary>
    /// Internal wire-boundary helper used strictly by CLI commands after fail-closed <see cref="KernSettingsOptions.TryGetDeclared"/>.
    /// </summary>
    internal async Task<SettingWriteResult> SetDeclaredFromWireAsync(
        ISettingKey definition,
        SettingScope scope,
        string scopeId,
        string rawValue,
        long? expectedVersion,
        CancellationToken cancellationToken)
    {
        if (scope == SettingScope.Global && !definition.Scopes.HasFlag(SettingScopes.Global))
        {
            return new SettingWriteResult(SettingWriteStatus.ValidationFailed, 0, $"Setting '{definition.Key}' does not allow global scope.");
        }

        if (scope == SettingScope.User && !definition.Scopes.HasFlag(SettingScopes.User))
        {
            return new SettingWriteResult(SettingWriteStatus.ValidationFailed, 0, $"Setting '{definition.Key}' does not allow user scope.");
        }

        if (definition.IsSecret)
        {
            return await WriteSecretAsync(definition.Key, scope, scopeId, rawValue, definition.ValidateBoxed, expectedVersion, actorId: null, cancellationToken);
        }

        object? parsed;
        try
        {
            if (definition.ValueType == typeof(string))
            {
                parsed = rawValue;
            }
            else
            {
                parsed = definition.DeserializeJson(rawValue);
            }
        }
        catch (JsonException)
        {
            return new SettingWriteResult(
                SettingWriteStatus.ValidationFailed,
                0,
                $"Value is not valid for setting '{definition.Key}' (expected {definition.ValueType.Name}).");
        }

        string? validationError = definition.ValidateBoxed(parsed);
        if (!string.IsNullOrEmpty(validationError))
        {
            return new SettingWriteResult(SettingWriteStatus.ValidationFailed, 0, validationError);
        }

        string json = definition.SerializeBoxed(parsed);
        if (!KernSettingsValidation.TryValidateValueJson(json, out string? sizeError))
        {
            return new SettingWriteResult(SettingWriteStatus.ValidationFailed, 0, sizeError);
        }

        SettingWriteResult writeResult = await _store.SetAsync(
            definition.Key,
            scope,
            scopeId,
            json,
            isEncrypted: false,
            expectedVersion,
            updatedByHash: null,
            cancellationToken);

        if (writeResult.Succeeded)
        {
            await InvalidateCacheAsync(scope, scopeId, cancellationToken);
        }

        RecordOperation(definition.Key, scope, "set", FormatOutcome(writeResult.Status));
        return writeResult;
    }

    internal async Task<bool> DeleteDeclaredFromWireAsync(
        ISettingKey definition,
        SettingScope scope,
        string scopeId,
        CancellationToken cancellationToken) =>
        await DeleteRecordAsync(definition.Key, scope, scopeId, cancellationToken);

    private async Task<SettingWriteResult> WriteNonSecretAsync<T>(
        string key,
        SettingScope scope,
        string scopeId,
        T value,
        Func<T, string?> validate,
        long? expectedVersion,
        string? actorId,
        CancellationToken cancellationToken)
    {
        string? validationError = validate(value);
        if (!string.IsNullOrEmpty(validationError))
        {
            RecordOperation(key, scope, "set", "validation_failed");
            return new SettingWriteResult(SettingWriteStatus.ValidationFailed, 0, validationError);
        }

        string json = JsonSerializer.Serialize(value, KernSettingsValidation.SerializerOptions);
        if (!KernSettingsValidation.TryValidateValueJson(json, out string? sizeError))
        {
            RecordOperation(key, scope, "set", "validation_failed");
            return new SettingWriteResult(SettingWriteStatus.ValidationFailed, 0, sizeError);
        }

        string? actorHash = string.IsNullOrWhiteSpace(actorId) ? null : KernSettingsValidation.HashIdentifier(actorId);
        SettingWriteResult result = await _store.SetAsync(
            key,
            scope,
            scopeId,
            json,
            isEncrypted: false,
            expectedVersion,
            actorHash,
            cancellationToken);

        if (result.Succeeded)
        {
            await InvalidateCacheAsync(scope, scopeId, cancellationToken);
        }

        RecordOperation(key, scope, "set", FormatOutcome(result.Status));
        return result;
    }

    private async Task<SettingWriteResult> WriteSecretAsync(
        string key,
        SettingScope scope,
        string scopeId,
        string value,
        Func<string, string?> validate,
        long? expectedVersion,
        string? actorId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(value);

        string? validationError = validate(value);
        if (!string.IsNullOrEmpty(validationError))
        {
            RecordOperation(key, scope, "set_secret", "validation_failed");
            return new SettingWriteResult(SettingWriteStatus.ValidationFailed, 0, validationError);
        }

        string protectedCiphertext = _secretProtector.Protect(value);
        string encryptedJson = JsonSerializer.Serialize(protectedCiphertext, KernSettingsValidation.SerializerOptions);
        if (!KernSettingsValidation.TryValidateValueJson(encryptedJson, out string? sizeError))
        {
            RecordOperation(key, scope, "set_secret", "validation_failed");
            return new SettingWriteResult(SettingWriteStatus.ValidationFailed, 0, sizeError);
        }

        string? actorHash = string.IsNullOrWhiteSpace(actorId) ? null : KernSettingsValidation.HashIdentifier(actorId);
        SettingWriteResult result = await _store.SetAsync(
            key,
            scope,
            scopeId,
            encryptedJson,
            isEncrypted: true,
            expectedVersion,
            actorHash,
            cancellationToken);

        if (result.Succeeded)
        {
            await InvalidateCacheAsync(scope, scopeId, cancellationToken);
        }

        RecordOperation(key, scope, "set_secret", FormatOutcome(result.Status));
        return result;
    }

    private static string FormatOutcome(SettingWriteStatus status) => status switch
    {
        SettingWriteStatus.Saved => "saved",
        SettingWriteStatus.Conflict => "conflict",
        SettingWriteStatus.ValidationFailed => "validation_failed",
        _ => "unknown",
    };

    private async Task<bool> DeleteRecordAsync(
        string key,
        SettingScope scope,
        string scopeId,
        CancellationToken cancellationToken)
    {
        bool deleted = await _store.DeleteAsync(key, scope, scopeId, cancellationToken);
        if (deleted)
        {
            await InvalidateCacheAsync(scope, scopeId, cancellationToken);
        }

        RecordOperation(key, scope, "reset", deleted ? "deleted" : "missing");
        return deleted;
    }

    private async ValueTask<SettingRecord?> GetRecordCachedAsync(
        string key,
        SettingScope scope,
        string scopeId,
        CancellationToken cancellationToken)
    {
        if (_cache is null)
        {
            return await _store.GetAsync(key, scope, scopeId, cancellationToken);
        }

        string scopeSegment = scope == SettingScope.Global
            ? "g"
            : "u:" + KernSettingsValidation.HashIdentifier(scopeId);
        string cacheKey = $"{KernSettingsConstants.CacheKeyPrefix}{scopeSegment}:{key}";
        string scopeTag = scope == SettingScope.Global
            ? KernSettingsConstants.GlobalCacheTag
            : KernSettingsConstants.UserCacheTagPrefix + KernSettingsValidation.HashIdentifier(scopeId);

        HybridCacheEntryOptions entryOptions = new()
        {
            Expiration = _options.CacheTtl,
            LocalCacheExpiration = _options.CacheTtl,
        };

        CachedSettingEnvelope envelope = await _cache.GetOrCreateAsync(
            cacheKey,
            state: (Store: _store, Key: key, Scope: scope, ScopeId: scopeId),
            factory: static async (state, ct) =>
            {
                SettingRecord? found = await state.Store.GetAsync(state.Key, state.Scope, state.ScopeId, ct);
                return new CachedSettingEnvelope(found);
            },
            options: entryOptions,
            tags: [KernSettingsConstants.CacheTag, scopeTag],
            cancellationToken: cancellationToken);

        return envelope.Record;
    }

    private ValueTask InvalidateCacheAsync(SettingScope scope, string scopeId, CancellationToken cancellationToken)
    {
        if (_cache is null)
        {
            return ValueTask.CompletedTask;
        }

        string tag = scope == SettingScope.Global
            ? KernSettingsConstants.GlobalCacheTag
            : KernSettingsConstants.UserCacheTagPrefix + KernSettingsValidation.HashIdentifier(scopeId);
        return _cache.RemoveByTagAsync(tag, cancellationToken);
    }

    private string? DecryptSecretRecord(SettingRecord record)
    {
        string? protectedCiphertext = JsonSerializer.Deserialize<string?>(record.ValueJson, KernSettingsValidation.SerializerOptions);
        if (string.IsNullOrEmpty(protectedCiphertext))
        {
            return null;
        }

        return record.IsEncrypted ? _secretProtector.Unprotect(protectedCiphertext) : protectedCiphertext;
    }

    private void EnsureDeclared(ISettingKey key, string paramName)
    {
        if (!_options.IsDeclared(key.Key))
        {
            throw new ArgumentException(
                $"Setting '{key.Key}' is not declared in KernSettingsOptions.",
                paramName);
        }
    }

    private static T DeserializeOrDefault<T>(string json, T fallback)
    {
        T? value = JsonSerializer.Deserialize<T>(json, KernSettingsValidation.SerializerOptions);
        return value is null ? fallback : value;
    }

    private static void RecordOperation(string key, SettingScope scope, string operation, string outcome)
    {
        string scopeLabel = scope == SettingScope.Global ? "global" : "user";
        using Activity? activity = KernDiagnostics.SettingsSource.StartActivity($"settings.{operation}");
        activity?.SetTag("kern.setting.key", key);
        activity?.SetTag("kern.setting.scope", scopeLabel);
        activity?.SetTag("kern.setting.operation", operation);
        activity?.SetTag("kern.setting.outcome", outcome);

        KernDiagnostics.SettingOperations.Add(
            1,
            new KeyValuePair<string, object?>("kern.setting.key", key),
            new KeyValuePair<string, object?>("kern.setting.scope", scopeLabel),
            new KeyValuePair<string, object?>("kern.setting.operation", operation),
            new KeyValuePair<string, object?>("kern.setting.outcome", outcome));
    }

    // Wrapper record lets HybridCache cache "not found" misses without storing plaintext secrets.
    private sealed record CachedSettingEnvelope(SettingRecord? Record);
}
