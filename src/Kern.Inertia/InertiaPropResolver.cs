using Microsoft.AspNetCore.Http;

namespace Kern.Inertia;

internal sealed class InertiaResolvedProps
{
    public Dictionary<string, object?> Props { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, List<string>> DeferredProps { get; } = new(StringComparer.Ordinal);

    public List<string> MergeProps { get; } = [];

    public List<string> PrependProps { get; } = [];

    public List<string> DeepMergeProps { get; } = [];

    public List<string> MatchPropsOn { get; } = [];

    public Dictionary<string, object> OnceProps { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, List<string>> LiveChannels { get; } = new(StringComparer.Ordinal);
}

internal static class InertiaPropResolver
{
    public static async Task<InertiaResolvedProps> ResolveAsync(
        HttpContext context,
        string component,
        InertiaProps sharedProps,
        InertiaProps pageProps,
        Dictionary<string, object?>? validationErrors,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        InertiaResolvedProps result = new();
        PartialReloadContext reload = PartialReloadContext.FromRequest(context.Request, component);

        // Preserve shared order while letting exact page keys override shared entries cleanly.
        List<KeyValuePair<string, object?>> mergedEntries = new(sharedProps.Count + pageProps.Count);
        foreach (KeyValuePair<string, object?> entry in sharedProps)
        {
            if (!pageProps.ContainsKey(entry.Key))
            {
                mergedEntries.Add(entry);
            }
        }

        foreach (KeyValuePair<string, object?> entry in pageProps)
        {
            mergedEntries.Add(entry);
        }

        foreach (KeyValuePair<string, object?> entry in mergedEntries)
        {
            await ResolveEntryAsync(
                entry.Key,
                entry.Value,
                context,
                reload,
                timeProvider,
                result,
                cancellationToken);
        }

        if (validationErrors is { Count: > 0 })
        {
            result.Props["errors"] = new Dictionary<string, object?>(validationErrors, StringComparer.Ordinal);
        }

        return result;
    }

    private static async Task ResolveEntryAsync(
        string path,
        object? rawValue,
        HttpContext context,
        PartialReloadContext reload,
        TimeProvider timeProvider,
        InertiaResolvedProps result,
        CancellationToken cancellationToken)
    {
        if (rawValue is InertiaProp prop)
        {
            // Record live channel subscriptions even when a prop is deferred or excluded from a partial reload.
            RecordLiveChannels(path, prop, result);

            if (!ShouldIncludeProp(path, prop, reload, result))
            {
                return;
            }

            object? resolvedValue = await prop.Resolver(context, cancellationToken);
            SetNestedValue(result.Props, path, resolvedValue);
            RecordPropMetadata(path, prop, reload, timeProvider, result);
            return;
        }

        if (rawValue is IDictionary<string, object?> dictionary && ContainsInertiaProp(dictionary))
        {
            foreach (KeyValuePair<string, object?> child in dictionary)
            {
                string childPath = string.IsNullOrEmpty(path) ? child.Key : $"{path}.{child.Key}";
                await ResolveEntryAsync(
                    childPath,
                    child.Value,
                    context,
                    reload,
                    timeProvider,
                    result,
                    cancellationToken);
            }

            return;
        }

        if (!ShouldIncludePlainValue(path, reload))
        {
            return;
        }

        SetNestedValue(result.Props, path, rawValue);
    }

    private static bool ShouldIncludePlainValue(string path, PartialReloadContext reload)
    {
        if (!reload.IsPartial)
        {
            return true;
        }

        if (reload.HasData && !MatchesSet(reload.Data, path))
        {
            return false;
        }

        if (MatchesSet(reload.Except, path))
        {
            return false;
        }

        return true;
    }

    private static bool ShouldIncludeProp(
        string path,
        InertiaProp prop,
        PartialReloadContext reload,
        InertiaResolvedProps result)
    {
        if (prop.IsOnce && !prop.IsFresh)
        {
            string onceKey = prop.OnceKey ?? path;
            bool explicitlyRequested = reload.IsPartial && reload.HasData && MatchesSet(reload.Data, path);
            if (!explicitlyRequested && reload.ExceptOnce.Contains(onceKey))
            {
                return false;
            }
        }

        if (prop.Load == InertiaPropLoad.Always)
        {
            return true;
        }

        if (!reload.IsPartial)
        {
            if (prop.Load == InertiaPropLoad.Optional)
            {
                return false;
            }

            if (prop.Load == InertiaPropLoad.Deferred)
            {
                string group = prop.DeferredGroup ?? "default";
                if (!result.DeferredProps.TryGetValue(group, out List<string>? keys))
                {
                    keys = [];
                    result.DeferredProps[group] = keys;
                }

                keys.Add(path);
                return false;
            }

            return true;
        }

        if (prop.Load is InertiaPropLoad.Optional or InertiaPropLoad.Deferred)
        {
            return reload.HasData &&
                MatchesSet(reload.Data, path) &&
                !MatchesSet(reload.Except, path);
        }

        return ShouldIncludePlainValue(path, reload);
    }

    private static void RecordPropMetadata(
        string path,
        InertiaProp prop,
        PartialReloadContext reload,
        TimeProvider timeProvider,
        InertiaResolvedProps result)
    {
        bool isReset = MatchesSet(reload.Reset, path);

        if (!isReset)
        {
            switch (prop.MergeMode)
            {
                case InertiaPropMerge.Append:
                    result.MergeProps.Add(path);
                    break;
                case InertiaPropMerge.Prepend:
                    result.PrependProps.Add(path);
                    break;
                case InertiaPropMerge.DeepMerge:
                    result.DeepMergeProps.Add(path);
                    break;
            }

            foreach (string matchKey in prop.MatchOnKeys)
            {
                result.MatchPropsOn.Add($"{path}.{matchKey}");
            }
        }

        if (prop.IsOnce)
        {
            string onceKey = prop.OnceKey ?? path;
            Dictionary<string, object> onceEntry = new(StringComparer.Ordinal)
            {
                ["prop"] = path,
            };

            if (prop.OnceTtl.HasValue)
            {
                onceEntry["expiresAt"] = timeProvider.GetUtcNow().Add(prop.OnceTtl.Value).ToUnixTimeMilliseconds();
            }

            result.OnceProps[onceKey] = onceEntry;
        }
    }

    private static void RecordLiveChannels(string path, InertiaProp prop, InertiaResolvedProps result)
    {
        foreach (string channel in prop.LiveChannels)
        {
            if (!result.LiveChannels.TryGetValue(channel, out List<string>? propKeys))
            {
                propKeys = [];
                result.LiveChannels[channel] = propKeys;
            }

            if (!propKeys.Contains(path))
            {
                propKeys.Add(path);
            }
        }
    }

    private static bool ContainsInertiaProp(IDictionary<string, object?> dictionary)
    {
        foreach (object? value in dictionary.Values)
        {
            if (value is InertiaProp)
            {
                return true;
            }

            if (value is IDictionary<string, object?> nested && ContainsInertiaProp(nested))
            {
                return true;
            }
        }

        return false;
    }

    private static void SetNestedValue(Dictionary<string, object?> root, string path, object? value)
    {
        int dotIndex = path.IndexOf('.', StringComparison.Ordinal);
        if (dotIndex < 0)
        {
            root[path] = value is IDictionary<string, object?> dict
                ? CloneDictionary(dict)
                : value;
            return;
        }

        string[] segments = path.Split('.');
        Dictionary<string, object?> current = root;

        for (int i = 0; i < segments.Length - 1; i++)
        {
            string segment = segments[i];
            if (current.TryGetValue(segment, out object? existing))
            {
                if (existing is Dictionary<string, object?> mutable)
                {
                    current = mutable;
                }
                else if (existing is IDictionary<string, object?> otherDict)
                {
                    Dictionary<string, object?> cloned = CloneDictionary(otherDict);
                    current[segment] = cloned;
                    current = cloned;
                }
                else
                {
                    Dictionary<string, object?> created = new(StringComparer.Ordinal);
                    current[segment] = created;
                    current = created;
                }
            }
            else
            {
                Dictionary<string, object?> created = new(StringComparer.Ordinal);
                current[segment] = created;
                current = created;
            }
        }

        string leaf = segments[^1];
        current[leaf] = value is IDictionary<string, object?> leafDict
            ? CloneDictionary(leafDict)
            : value;
    }

    private static Dictionary<string, object?> CloneDictionary(IDictionary<string, object?> source)
    {
        Dictionary<string, object?> clone = new(source.Count, StringComparer.Ordinal);
        foreach (KeyValuePair<string, object?> entry in source)
        {
            clone[entry.Key] = entry.Value is IDictionary<string, object?> nested
                ? CloneDictionary(nested)
                : entry.Value;
        }

        return clone;
    }

    private static bool MatchesSet(HashSet<string> set, string path)
    {
        if (set.Count == 0)
        {
            return false;
        }

        if (set.Contains(path))
        {
            return true;
        }

        int dotIndex = path.IndexOf('.', StringComparison.Ordinal);
        while (dotIndex >= 0)
        {
            if (set.Contains(path[..dotIndex]))
            {
                return true;
            }

            dotIndex = path.IndexOf('.', dotIndex + 1, StringComparison.Ordinal);
        }

        return false;
    }

    private sealed class PartialReloadContext
    {
        private PartialReloadContext(
            bool isPartial,
            bool hasData,
            HashSet<string> data,
            HashSet<string> except,
            HashSet<string> reset,
            HashSet<string> exceptOnce)
        {
            IsPartial = isPartial;
            HasData = hasData;
            Data = data;
            Except = except;
            Reset = reset;
            ExceptOnce = exceptOnce;
        }

        public bool IsPartial { get; }

        public bool HasData { get; }

        public HashSet<string> Data { get; }

        public HashSet<string> Except { get; }

        public HashSet<string> Reset { get; }

        public HashSet<string> ExceptOnce { get; }

        public static PartialReloadContext FromRequest(HttpRequest request, string component)
        {
            string? partialComponent = request.Headers[InertiaHeaderNames.PartialComponent].FirstOrDefault();
            bool isPartial = string.Equals(partialComponent, component, StringComparison.Ordinal);

            HashSet<string> data = ParseCsvHeader(request.Headers[InertiaHeaderNames.PartialData].FirstOrDefault());
            HashSet<string> except = ParseCsvHeader(request.Headers[InertiaHeaderNames.PartialExcept].FirstOrDefault());
            HashSet<string> reset = ParseCsvHeader(request.Headers[InertiaHeaderNames.Reset].FirstOrDefault());
            HashSet<string> exceptOnce = ParseCsvHeader(request.Headers[InertiaHeaderNames.ExceptOnceProps].FirstOrDefault());

            return new PartialReloadContext(
                isPartial,
                hasData: data.Count > 0,
                data,
                except,
                reset,
                exceptOnce);
        }

        private static HashSet<string> ParseCsvHeader(string? raw)
        {
            HashSet<string> values = new(StringComparer.Ordinal);
            if (string.IsNullOrWhiteSpace(raw))
            {
                return values;
            }

            foreach (string part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (part.Length > 0)
                {
                    values.Add(part);
                }
            }

            return values;
        }
    }
}
