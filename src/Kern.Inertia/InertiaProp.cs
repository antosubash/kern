using System.Text.RegularExpressions;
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

public sealed partial class InertiaProp
{
    private const int _maxLiveChannelLength = 128;

    private string[] _matchOnKeys = [];
    private string[] _liveChannels = [];

    [GeneratedRegex(@"\A[a-z][a-z0-9:._-]{0,127}\z", RegexOptions.CultureInvariant)]
    private static partial Regex LiveChannelPattern();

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

    public IReadOnlyList<string> LiveChannels => _liveChannels;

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

    public InertiaProp Live(params string[] channels)
    {
        ArgumentNullException.ThrowIfNull(channels);

        if (channels.Length == 0)
        {
            throw new ArgumentException("At least one live channel must be specified.", nameof(channels));
        }

        List<string> merged = [.. _liveChannels];
        HashSet<string> seen = new(_liveChannels, StringComparer.Ordinal);

        foreach (string channel in channels)
        {
            if (string.IsNullOrEmpty(channel) ||
                channel.Length > _maxLiveChannelLength ||
                channel.EndsWith(':', StringComparison.Ordinal) ||
                channel.Contains("::", StringComparison.Ordinal) ||
                !LiveChannelPattern().IsMatch(channel))
            {
                throw new ArgumentException(
                    $"Invalid live channel name '{channel}'.",
                    nameof(channels));
            }

            if (seen.Add(channel))
            {
                merged.Add(channel);
            }
        }

        _liveChannels = [.. merged];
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
