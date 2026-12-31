using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Kern.Core.Settings;

/// <summary>
/// Shared constants for multi-node settings.
/// </summary>
public static class KernSettingsConstants
{
    public const string CacheTag = "kern:settings";
    public const string GlobalCacheTag = "kern:settings:global";
    public const string UserCacheTagPrefix = "kern:settings:u:";
    public const string CacheKeyPrefix = "kern:settings:v1:";
    public const string SecretProtectionPurpose = "Kern.Settings.Secret.v1";

    public static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan MaxCacheTtl = TimeSpan.FromHours(1);
}

/// <summary>
/// Persistence scope for a setting row.
/// </summary>
public enum SettingScope
{
    Global = 0,
    User = 1,
}

/// <summary>
/// Allowed scopes for a declared setting key.
/// </summary>
[Flags]
public enum SettingScopes
{
    None = 0,
    Global = 1,
    User = 2,
    UserOrGlobal = Global | User,
}

/// <summary>
/// Non-generic metadata contract implemented by every strongly-typed setting key.
/// </summary>
public interface ISettingKey
{
    string Key { get; }

    Type ValueType { get; }

    SettingScopes Scopes { get; }

    bool IsSecret { get; }

    bool IsPublic { get; }

    string? Description { get; }

    string SerializeDefaultJson();

    string? ValidateBoxed(object? value);

    object? DeserializeJson(string json);

    string SerializeBoxed(object? value);
}

/// <summary>
/// Strongly-typed key for a global (application-wide) non-secret setting.
/// Enforces at compile time that callers cannot write a global-only setting to a user scope.
/// </summary>
public sealed class GlobalSettingKey<T> : ISettingKey
{
    private readonly Func<T, string?>? _validate;

    internal GlobalSettingKey(
        string key,
        T defaultValue,
        bool isPublic,
        string? description,
        Func<T, string?>? validate)
    {
        KernSettingsValidation.ValidateKey(key, nameof(key));
        if (!KernSettingsValidation.TryValidateDescription(description, out string? descError))
        {
            throw new ArgumentException(descError, nameof(description));
        }

        Key = key;
        DefaultValue = defaultValue;
        IsPublic = isPublic;
        Description = description;
        _validate = validate;
    }

    public string Key { get; }

    public T DefaultValue { get; }

    public Type ValueType => typeof(T);

    public SettingScopes Scopes => SettingScopes.Global;

    public bool IsSecret => false;

    public bool IsPublic { get; }

    public string? Description { get; }

    public string? Validate(T value) => _validate?.Invoke(value);

    public string SerializeDefaultJson() =>
        JsonSerializer.Serialize(DefaultValue, KernSettingsValidation.SerializerOptions);

    public string? ValidateBoxed(object? value) =>
        value is T typed ? Validate(typed) : $"Expected value of type {typeof(T).Name}.";

    public object? DeserializeJson(string json) =>
        JsonSerializer.Deserialize<T>(json, KernSettingsValidation.SerializerOptions);

    public string SerializeBoxed(object? value) =>
        JsonSerializer.Serialize((T)value!, KernSettingsValidation.SerializerOptions);

    public override string ToString() => Key;
}

/// <summary>
/// Strongly-typed key for a user-overridable setting with global fallback.
/// Resolution order: User override -&gt; Global override -&gt; Declared default.
/// </summary>
public sealed class UserSettingKey<T> : ISettingKey
{
    private readonly Func<T, string?>? _validate;

    internal UserSettingKey(
        string key,
        T defaultValue,
        bool isPublic,
        string? description,
        Func<T, string?>? validate)
    {
        KernSettingsValidation.ValidateKey(key, nameof(key));
        if (!KernSettingsValidation.TryValidateDescription(description, out string? descError))
        {
            throw new ArgumentException(descError, nameof(description));
        }

        Key = key;
        DefaultValue = defaultValue;
        IsPublic = isPublic;
        Description = description;
        _validate = validate;
    }

    public string Key { get; }

    public T DefaultValue { get; }

    public Type ValueType => typeof(T);

    public SettingScopes Scopes => SettingScopes.UserOrGlobal;

    public bool IsSecret => false;

    public bool IsPublic { get; }

    public string? Description { get; }

    public string? Validate(T value) => _validate?.Invoke(value);

    public string SerializeDefaultJson() =>
        JsonSerializer.Serialize(DefaultValue, KernSettingsValidation.SerializerOptions);

    public string? ValidateBoxed(object? value) =>
        value is T typed ? Validate(typed) : $"Expected value of type {typeof(T).Name}.";

    public object? DeserializeJson(string json) =>
        JsonSerializer.Deserialize<T>(json, KernSettingsValidation.SerializerOptions);

    public string SerializeBoxed(object? value) =>
        JsonSerializer.Serialize((T)value!, KernSettingsValidation.SerializerOptions);

    public override string ToString() => Key;
}

/// <summary>
/// Strongly-typed key for a global secret setting encrypted at rest via <c>IDataProtectionProvider</c>.
/// Cannot be marked <c>isPublic</c> at compile time (Rule 13 &amp; Rule 14).
/// </summary>
public sealed class GlobalSecretSettingKey : ISettingKey
{
    private readonly Func<string, string?>? _validate;

    internal GlobalSecretSettingKey(string key, string? description, Func<string, string?>? validate)
    {
        KernSettingsValidation.ValidateKey(key, nameof(key));
        if (!KernSettingsValidation.TryValidateDescription(description, out string? descError))
        {
            throw new ArgumentException(descError, nameof(description));
        }

        Key = key;
        Description = description;
        _validate = validate;
    }

    public string Key { get; }

    public Type ValueType => typeof(string);

    public SettingScopes Scopes => SettingScopes.Global;

    public bool IsSecret => true;

    public bool IsPublic => false;

    public string? Description { get; }

    public string? Validate(string value) => _validate?.Invoke(value);

    public string SerializeDefaultJson() => "null";

    public string? ValidateBoxed(object? value) =>
        value is string text ? Validate(text) : "Secret setting value must be a string.";

    public object? DeserializeJson(string json) =>
        JsonSerializer.Deserialize<string?>(json, KernSettingsValidation.SerializerOptions);

    public string SerializeBoxed(object? value) =>
        JsonSerializer.Serialize((string?)value, KernSettingsValidation.SerializerOptions);

    public override string ToString() => Key;
}

/// <summary>
/// Strongly-typed key for a user-scoped secret setting (with optional global fallback) encrypted at rest.
/// Cannot be marked <c>isPublic</c> at compile time (Rule 13 &amp; Rule 14).
/// </summary>
public sealed class UserSecretSettingKey : ISettingKey
{
    private readonly Func<string, string?>? _validate;

    internal UserSecretSettingKey(string key, string? description, Func<string, string?>? validate)
    {
        KernSettingsValidation.ValidateKey(key, nameof(key));
        if (!KernSettingsValidation.TryValidateDescription(description, out string? descError))
        {
            throw new ArgumentException(descError, nameof(description));
        }

        Key = key;
        Description = description;
        _validate = validate;
    }

    public string Key { get; }

    public Type ValueType => typeof(string);

    public SettingScopes Scopes => SettingScopes.UserOrGlobal;

    public bool IsSecret => true;

    public bool IsPublic => false;

    public string? Description { get; }

    public string? Validate(string value) => _validate?.Invoke(value);

    public string SerializeDefaultJson() => "null";

    public string? ValidateBoxed(object? value) =>
        value is string text ? Validate(text) : "Secret setting value must be a string.";

    public object? DeserializeJson(string json) =>
        JsonSerializer.Deserialize<string?>(json, KernSettingsValidation.SerializerOptions);

    public string SerializeBoxed(object? value) =>
        JsonSerializer.Serialize((string?)value, KernSettingsValidation.SerializerOptions);

    public override string ToString() => Key;
}

/// <summary>
/// Factory methods for declaring strongly-typed setting keys without hardcoded key strings.
/// Automatically derives canonical storage keys from the declaring C# member name via <see cref="CallerMemberNameAttribute"/>.
/// </summary>
public static class SettingKey
{
    public static GlobalSettingKey<T> Global<T>(
        T defaultValue,
        bool isPublic = false,
        string? description = null,
        Func<T, string?>? validate = null,
        string? key = null,
        [CallerMemberName] string? memberName = null) =>
        new(ResolveKey(key, memberName), defaultValue, isPublic, description, validate);

    public static UserSettingKey<T> UserOrGlobal<T>(
        T defaultValue,
        bool isPublic = false,
        string? description = null,
        Func<T, string?>? validate = null,
        string? key = null,
        [CallerMemberName] string? memberName = null) =>
        new(ResolveKey(key, memberName), defaultValue, isPublic, description, validate);

    public static GlobalSecretSettingKey GlobalSecret(
        string? description = null,
        Func<string, string?>? validate = null,
        string? key = null,
        [CallerMemberName] string? memberName = null) =>
        new(ResolveKey(key, memberName), description, validate);

    public static UserSecretSettingKey UserSecret(
        string? description = null,
        Func<string, string?>? validate = null,
        string? key = null,
        [CallerMemberName] string? memberName = null) =>
        new(ResolveKey(key, memberName), description, validate);

    private static string ResolveKey(string? explicitKey, string? memberName)
    {
        if (!string.IsNullOrEmpty(explicitKey))
        {
            return explicitKey;
        }

        if (string.IsNullOrWhiteSpace(memberName))
        {
            throw new ArgumentException("A setting key or declaring member name is required.", nameof(memberName));
        }

        return KernSettingsValidation.ToCanonicalKey(memberName);
    }
}

/// <summary>
/// Persisted setting row stored in <see cref="ISettingStore"/>.
/// </summary>
public sealed record SettingRecord(
    string Key,
    SettingScope Scope,
    string ScopeId,
    string ValueJson,
    bool IsEncrypted,
    long Version,
    DateTimeOffset UpdatedAt,
    string? UpdatedByHash);

/// <summary>
/// Outcome of an optimistic-concurrency setting write.
/// </summary>
public enum SettingWriteStatus
{
    Saved = 0,
    Conflict = 1,
    ValidationFailed = 2,
}

/// <summary>
/// Typed result returned by setting write operations.
/// </summary>
public sealed record SettingWriteResult(
    SettingWriteStatus Status,
    long Version,
    string? Error = null)
{
    public bool Succeeded => Status == SettingWriteStatus.Saved;
}
