using Microsoft.AspNetCore.Http;

namespace Kern.Inertia;

public enum InertiaPropLoad
{
    Eager,
    Always,
    Optional,
    Deferred,
}

public enum InertiaPropMerge
{
    None,
    Append,
    Prepend,
    DeepMerge,
}

public sealed class InertiaProp
{
    private string[] _matchOnKeys = [];

    internal InertiaProp(
        InertiaPropLoad load,
        Func<HttpContext, CancellationToken, Task<object?>> resolver,
        string? deferredGroup = null,
        bool isLazy = false)
    {
        ArgumentNullException.ThrowIfNull(resolver);

        Load = load;
        Resolver = resolver;
        IsLazy = isLazy;

        if (load == InertiaPropLoad.Deferred)
        {
            string group = deferredGroup ?? "default";
            ArgumentException.ThrowIfNullOrWhiteSpace(group);
            DeferredGroup = group;
        }
        else if (deferredGroup is not null)
        {
            throw new InvalidOperationException("Deferred group can only be set on deferred props.");
        }
    }

    public InertiaPropLoad Load { get; }

    public string? DeferredGroup { get; private set; }

    public InertiaPropMerge MergeMode { get; private set; }

    public IReadOnlyList<string> MatchOnKeys => _matchOnKeys;

    public bool IsOnce { get; private set; }

    public string? OnceKey { get; private set; }

    public TimeSpan? OnceTtl { get; private set; }

    public bool IsFresh { get; private set; }

    internal bool IsLazy { get; }

    internal Func<HttpContext, CancellationToken, Task<object?>> Resolver { get; }

    public InertiaProp Merge()
    {
        MergeMode = InertiaPropMerge.Append;
        return this;
    }

    public InertiaProp Prepend()
    {
        MergeMode = InertiaPropMerge.Prepend;
        return this;
    }

    public InertiaProp DeepMerge()
    {
        MergeMode = InertiaPropMerge.DeepMerge;
        return this;
    }

    public InertiaProp MatchOn(params string[] keys)
    {
        ArgumentNullException.ThrowIfNull(keys);

        if (keys.Length == 0)
        {
            throw new ArgumentException("At least one match key must be specified.", nameof(keys));
        }

        string[] validated = new string[keys.Length];
        for (int i = 0; i < keys.Length; i++)
        {
            string key = keys[i];
            ArgumentException.ThrowIfNullOrWhiteSpace(key, nameof(keys));
            validated[i] = key;
        }

        _matchOnKeys = validated;
        return this;
    }

    public InertiaProp Once(string? key = null, TimeSpan? ttl = null)
    {
        if (key is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(key);
        }

        if (ttl.HasValue && ttl.Value <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ttl), ttl, "Once prop TTL must be positive.");
        }

        IsOnce = true;
        OnceKey = key;
        OnceTtl = ttl;
        return this;
    }

    public InertiaProp Fresh()
    {
        IsFresh = true;
        return this;
    }

    public InertiaProp Group(string group)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(group);

        if (Load != InertiaPropLoad.Deferred)
        {
            throw new InvalidOperationException("Group can only be set on deferred props.");
        }

        DeferredGroup = group;
        return this;
    }
}
