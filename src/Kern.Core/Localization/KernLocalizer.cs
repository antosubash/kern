using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;

namespace Kern.Core.Localization;

/// <summary>
/// Lock-free message catalog localizer supporting culture fallback, formatted interpolation,
/// and pluralization using the active request's <see cref="CultureInfo.CurrentUICulture"/>.
/// </summary>
public interface IKernLocalizer
{
    CultureInfo CurrentCulture { get; }

    IReadOnlyList<string> SupportedCultures { get; }

    string Get(string key, string? culture = null);

    string Format(string key, params object?[] args);

    string Plural(string singularKey, string pluralKey, long count, string? culture = null);

    IReadOnlyDictionary<string, string> GetCatalog(string? culture = null);
}

/// <summary>
/// Default <see cref="IKernLocalizer"/> backed by immutable <see cref="FrozenDictionary{TKey, TValue}"/>
/// catalogs loaded at startup (zero allocations on static key lookup, zero static mutable state — Rule 9).
/// </summary>
public sealed class KernLocalizer : IKernLocalizer
{
    private readonly string _defaultCulture;
    private readonly bool _throwOnMissingKey;
    private readonly string[] _supportedCultures;
    private readonly FrozenDictionary<string, FrozenDictionary<string, string>> _catalogs;
    private readonly FrozenDictionary<string, string> _defaultCatalog;

    public KernLocalizer(KernLocalizationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        KernLocalizationValidation.ValidateOptions(options);

        _defaultCulture = options.DefaultCulture;
        _throwOnMissingKey = options.ThrowOnMissingKey;
        _supportedCultures = [.. options.SupportedCultures.Distinct(StringComparer.OrdinalIgnoreCase)];

        Dictionary<string, Dictionary<string, string>> raw = new(StringComparer.OrdinalIgnoreCase);

        // 1. Load optional JSON catalog files from ResourcesPath ({culture}.json).
        if (!string.IsNullOrWhiteSpace(options.ResourcesPath) && Directory.Exists(options.ResourcesPath))
        {
            foreach (string culture in _supportedCultures)
            {
                string filePath = Path.Combine(options.ResourcesPath, $"{culture}.json");
                if (File.Exists(filePath))
                {
                    string json = File.ReadAllText(filePath);
                    Dictionary<string, string>? parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
                    if (parsed is not null)
                    {
                        MergeInto(raw, culture, parsed);
                    }
                }
            }
        }

        // 2. Overlay inline catalogs.
        foreach (KeyValuePair<string, Dictionary<string, string>> entry in options.InlineCatalogs)
        {
            MergeInto(raw, entry.Key, entry.Value);
        }

        // 3. Pre-merge default culture fallback into every supported culture so runtime lookup is a single O(1) dictionary read.
        Dictionary<string, string> defaultBase = raw.TryGetValue(_defaultCulture, out Dictionary<string, string>? def)
            ? new Dictionary<string, string>(def, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);

        Dictionary<string, FrozenDictionary<string, string>> frozen = new(StringComparer.OrdinalIgnoreCase);
        _defaultCatalog = defaultBase.ToFrozenDictionary(StringComparer.Ordinal);
        frozen[_defaultCulture] = _defaultCatalog;

        foreach (string culture in _supportedCultures)
        {
            if (string.Equals(culture, _defaultCulture, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Dictionary<string, string> merged = new(defaultBase, StringComparer.Ordinal);
            if (raw.TryGetValue(culture, out Dictionary<string, string>? specific))
            {
                foreach (KeyValuePair<string, string> kv in specific)
                {
                    merged[kv.Key] = kv.Value;
                }
            }

            frozen[culture] = merged.ToFrozenDictionary(StringComparer.Ordinal);
        }

        _catalogs = frozen.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    public CultureInfo CurrentCulture => CultureInfo.CurrentUICulture;

    public IReadOnlyList<string> SupportedCultures => _supportedCultures;

    public string Get(string key, string? culture = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        FrozenDictionary<string, string> catalog = ResolveCatalog(culture);
        if (catalog.TryGetValue(key, out string? value))
        {
            return value;
        }

        if (_throwOnMissingKey)
        {
            throw new KeyNotFoundException($"Missing localization key '{key}' for culture '{culture ?? CurrentCulture.Name}'.");
        }

        return key;
    }

    public string Format(string key, params object?[] args)
    {
        string template = Get(key);
        return args.Length == 0
            ? template
            : string.Format(CurrentCulture, template, args);
    }

    public string Plural(string singularKey, string pluralKey, long count, string? culture = null)
    {
        string template = Get(count == 1 ? singularKey : pluralKey, culture);
        CultureInfo effectiveCulture = string.IsNullOrWhiteSpace(culture)
            ? CurrentCulture
            : CultureInfo.GetCultureInfo(culture);
        return string.Format(effectiveCulture, template, count);
    }

    public IReadOnlyDictionary<string, string> GetCatalog(string? culture = null) =>
        ResolveCatalog(culture);

    private FrozenDictionary<string, string> ResolveCatalog(string? culture)
    {
        string name = string.IsNullOrWhiteSpace(culture) ? CurrentCulture.Name : culture;
        if (_catalogs.TryGetValue(name, out FrozenDictionary<string, string>? exact))
        {
            return exact;
        }

        int dash = name.IndexOf('-', StringComparison.Ordinal);
        if (dash > 0 && _catalogs.TryGetValue(name[..dash], out FrozenDictionary<string, string>? parent))
        {
            return parent;
        }

        return _defaultCatalog;
    }

    private static void MergeInto(
        Dictionary<string, Dictionary<string, string>> target,
        string culture,
        Dictionary<string, string> source)
    {
        if (!target.TryGetValue(culture, out Dictionary<string, string>? existing))
        {
            existing = new Dictionary<string, string>(StringComparer.Ordinal);
            target[culture] = existing;
        }

        foreach (KeyValuePair<string, string> kv in source)
        {
            existing[kv.Key] = kv.Value;
        }
    }
}
