using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.Caching.Distributed;

namespace Kern.Cache.OutputCache;

/// <summary>
/// Multi-node ASP.NET Core <see cref="IOutputCacheStore"/> backed by <see cref="IKernCacheStore"/>
/// (PostgreSQL, Redis, or InMemory). Uses O(1) epoch-based tag invalidation and SHA-256 hashed
/// storage keys so raw URLs, query strings, and tags never enter backing storage keys (Rules 9 &amp; 14).
/// </summary>
public sealed class KernOutputCacheStore : IOutputCacheStore
{
    private const uint _envelopeMagic = 0x4B4F4331; // "KOC1"
    private const int _tagEpochBytes = 16;
    private static readonly TimeSpan _tagEpochTtl = TimeSpan.FromDays(7);

    private readonly IKernCacheStore _cacheStore;

    public KernOutputCacheStore(IKernCacheStore cacheStore)
    {
        ArgumentNullException.ThrowIfNull(cacheStore);
        _cacheStore = cacheStore;
    }

    public async ValueTask<byte[]?> GetAsync(string key, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        cancellationToken.ThrowIfCancellationRequested();

        string storageKey = EntryStorageKey(key);
        byte[]? raw = await _cacheStore.GetAsync(storageKey, cancellationToken);
        if (raw is null)
        {
            return null;
        }

        if (!TryDecodeEnvelope(raw, out (string TagStorageKey, byte[] ExpectedEpoch)[] tags, out byte[] payload))
        {
            return null;
        }

        for (int i = 0; i < tags.Length; i++)
        {
            byte[]? currentEpoch = await _cacheStore.GetAsync(tags[i].TagStorageKey, cancellationToken);
            if (!EpochMatches(tags[i].ExpectedEpoch, currentEpoch))
            {
                return null;
            }
        }

        return payload;
    }

    public async ValueTask SetAsync(
        string key,
        byte[] value,
        string[]? tags,
        TimeSpan validFor,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(value);
        cancellationToken.ThrowIfCancellationRequested();

        if (validFor <= TimeSpan.Zero)
        {
            return;
        }

        (string TagStorageKey, byte[] Epoch)[] resolvedTags = [];
        if (tags is { Length: > 0 })
        {
            List<(string TagStorageKey, byte[] Epoch)> list = new(tags.Length);
            HashSet<string> seen = new(StringComparer.Ordinal);

            for (int i = 0; i < tags.Length; i++)
            {
                string tag = tags[i];
                if (string.IsNullOrWhiteSpace(tag) || !seen.Add(tag))
                {
                    continue;
                }

                string tagKey = TagStorageKey(tag);
                byte[]? existingEpoch = await _cacheStore.GetAsync(tagKey, cancellationToken);
                list.Add((tagKey, existingEpoch is { Length: _tagEpochBytes } ? existingEpoch : []));
            }

            resolvedTags = [.. list];
        }

        byte[] envelope = EncodeEnvelope(resolvedTags, value);
        await _cacheStore.SetAsync(
            EntryStorageKey(key),
            envelope,
            new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = validFor },
            cancellationToken);
    }

    public async ValueTask EvictByTagAsync(string tag, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tag);
        cancellationToken.ThrowIfCancellationRequested();

        byte[] nextEpoch = Guid.NewGuid().ToByteArray();
        await _cacheStore.SetAsync(
            TagStorageKey(tag),
            nextEpoch,
            new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = _tagEpochTtl },
            cancellationToken);
    }

    private static string EntryStorageKey(string key) =>
        $"oc:e:{HashSha256(key)}";

    private static string TagStorageKey(string tag) =>
        $"oc:t:{HashSha256(tag)}";

    private static string HashSha256(string input) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)));

    private static bool EpochMatches(byte[] expected, byte[]? current)
    {
        if (expected.Length == 0)
        {
            return current is null || current.Length == 0;
        }

        return current is not null && expected.AsSpan().SequenceEqual(current);
    }

    private static byte[] EncodeEnvelope((string TagStorageKey, byte[] Epoch)[] tags, byte[] payload)
    {
        int totalLength = 8 + payload.Length;
        byte[][] keyBytes = new byte[tags.Length][];
        for (int i = 0; i < tags.Length; i++)
        {
            keyBytes[i] = Encoding.UTF8.GetBytes(tags[i].TagStorageKey);
            totalLength += 2 + keyBytes[i].Length + 1 + tags[i].Epoch.Length;
        }

        byte[] buffer = new byte[totalLength];
        Span<byte> span = buffer;
        BinaryPrimitives.WriteUInt32LittleEndian(span, _envelopeMagic);
        BinaryPrimitives.WriteInt32LittleEndian(span[4..], tags.Length);
        int offset = 8;

        for (int i = 0; i < tags.Length; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(span[offset..], (ushort)keyBytes[i].Length);
            offset += 2;
            keyBytes[i].CopyTo(span[offset..]);
            offset += keyBytes[i].Length;

            byte epochLen = (byte)tags[i].Epoch.Length;
            span[offset++] = epochLen;
            if (epochLen > 0)
            {
                tags[i].Epoch.CopyTo(span[offset..]);
                offset += epochLen;
            }
        }

        payload.CopyTo(span[offset..]);
        return buffer;
    }

    private static bool TryDecodeEnvelope(
        byte[] raw,
        out (string TagStorageKey, byte[] ExpectedEpoch)[] tags,
        out byte[] payload)
    {
        tags = [];
        payload = [];

        if (raw.Length < 8 || BinaryPrimitives.ReadUInt32LittleEndian(raw) != _envelopeMagic)
        {
            return false;
        }

        int tagCount = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(4, 4));
        if (tagCount < 0 || tagCount > 256)
        {
            return false;
        }

        int offset = 8;
        if (tagCount > 0)
        {
            tags = new (string, byte[])[tagCount];
            for (int i = 0; i < tagCount; i++)
            {
                if (offset + 2 > raw.Length)
                {
                    return false;
                }

                int keyLen = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(offset, 2));
                offset += 2;
                if (offset + keyLen + 1 > raw.Length)
                {
                    return false;
                }

                string tagKey = Encoding.UTF8.GetString(raw, offset, keyLen);
                offset += keyLen;

                int epochLen = raw[offset++];
                if (offset + epochLen > raw.Length)
                {
                    return false;
                }

                byte[] epoch = epochLen == 0 ? [] : raw.AsSpan(offset, epochLen).ToArray();
                offset += epochLen;
                tags[i] = (tagKey, epoch);
            }
        }

        payload = raw.AsSpan(offset).ToArray();
        return true;
    }
}
