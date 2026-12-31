namespace Kern.Core.Settings;

/// <summary>
/// Configuration and compile-time declared settings registry for multi-node settings.
/// </summary>
public sealed class KernSettingsOptions
{
    private readonly Dictionary<string, ISettingKey> _declared = new(StringComparer.Ordinal);
    private readonly List<string> _declarationErrors = [];

    /// <summary>
    /// Optional PostgreSQL connection string for <c>PostgresSettingStore</c>.
    /// When omitted, <see cref="InMemorySettingStore"/> is used for local dev and tests.
    /// </summary>
    public string? PostgresConnectionString { get; set; }

    /// <summary>
    /// Duration setting records remain cached in <c>HybridCache</c>.
    /// </summary>
    public TimeSpan CacheTtl { get; set; } = KernSettingsConstants.DefaultCacheTtl;

    public IReadOnlyDictionary<string, ISettingKey> DeclaredSettings => _declared;

    internal IReadOnlyList<string> DeclarationErrors => _declarationErrors;

    public KernSettingsOptions Register(ISettingKey key)
    {
        if (key is null)
        {
            _declarationErrors.Add("Declared setting key must not be null.");
            return this;
        }

        if (!KernSettingsValidation.TryValidateKey(key.Key, out string? keyError))
        {
            _declarationErrors.Add($"Declared setting '{key.Key}' is invalid: {keyError}");
            return this;
        }

        if (_declared.ContainsKey(key.Key))
        {
            _declarationErrors.Add($"Setting '{key.Key}' is declared more than once.");
            return this;
        }

        if (key.IsSecret && key.IsPublic)
        {
            _declarationErrors.Add($"Secret setting '{key.Key}' cannot be marked public (Rule 14).");
            return this;
        }

        if (!KernSettingsValidation.TryValidateDescription(key.Description, out string? descError))
        {
            _declarationErrors.Add($"Setting '{key.Key}' description is invalid: {descError}");
        }

        if (!key.IsSecret)
        {
            string defaultJson = key.SerializeDefaultJson();
            if (!KernSettingsValidation.TryValidateValueJson(defaultJson, out string? sizeError))
            {
                _declarationErrors.Add($"Setting '{key.Key}' default value is invalid: {sizeError}");
            }

            object? defaultValue = key.DeserializeJson(defaultJson);
            string? validationError = key.ValidateBoxed(defaultValue);
            if (!string.IsNullOrEmpty(validationError))
            {
                _declarationErrors.Add($"Setting '{key.Key}' default value failed validation: {validationError}");
            }
        }

        _declared[key.Key] = key;
        return this;
    }

    public KernSettingsOptions Register(IEnumerable<ISettingKey> keys)
    {
        if (keys is null)
        {
            _declarationErrors.Add("Declared setting key collection must not be null.");
            return this;
        }

        foreach (ISettingKey key in keys)
        {
            Register(key);
        }

        return this;
    }

    public bool IsDeclared(string key) =>
        !string.IsNullOrEmpty(key) && _declared.ContainsKey(key);

    public bool TryGetDeclared(string? key, out ISettingKey definition)
    {
        if (!string.IsNullOrEmpty(key) && _declared.TryGetValue(key, out ISettingKey? found))
        {
            definition = found;
            return true;
        }

        definition = null!;
        return false;
    }

    public IReadOnlyList<string> CollectValidationErrors()
    {
        List<string> errors = [.. _declarationErrors];

        if (CacheTtl <= TimeSpan.Zero || CacheTtl > KernSettingsConstants.MaxCacheTtl)
        {
            errors.Add($"Settings.CacheTtl must be greater than zero and at most {KernSettingsConstants.MaxCacheTtl}.");
        }

        return errors;
    }
}
