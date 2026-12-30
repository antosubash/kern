using System.Buffers;
using System.Security.Cryptography;

namespace Kern.Storage;

internal static class StorageStreamHelpers
{
    private const int _bufferSize = 81920;

    internal static void ValidateDeclaredLength(Stream content, long? declaredLength, long maxBytes)
    {
        if (declaredLength.HasValue)
        {
            if (declaredLength.Value < 0)
            {
                throw new StorageValidationException("Declared ContentLength must not be negative.");
            }

            if (declaredLength.Value > maxBytes)
            {
                throw new StorageValidationException(
                    $"Upload size exceeds the configured maximum of {maxBytes} bytes.");
            }
        }

        if (content.CanSeek)
        {
            long remaining = content.Length - content.Position;
            if (remaining > maxBytes)
            {
                throw new StorageValidationException(
                    $"Upload size exceeds the configured maximum of {maxBytes} bytes.");
            }
        }
    }

    internal static async Task<(long BytesWritten, string ETag)> CopyBoundedWithHashAsync(
        Stream source,
        Stream destination,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(_bufferSize);
        long total = 0;

        try
        {
            using IncrementalHash hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            while (true)
            {
                int read = await source.ReadAsync(buffer.AsMemory(0, _bufferSize), cancellationToken);
                if (read == 0)
                {
                    break;
                }

                total += read;
                if (total > maxBytes)
                {
                    throw new StorageValidationException(
                        $"Upload size exceeds the configured maximum of {maxBytes} bytes.");
                }

                hasher.AppendData(buffer, 0, read);
                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }

            byte[] digest = hasher.GetHashAndReset();
            string etag = $"\"{Convert.ToHexStringLower(digest)}\"";
            return (total, etag);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    internal static async Task<(byte[] Bytes, string ETag)> ReadAllBoundedWithHashAsync(
        Stream source,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        if (source.CanSeek)
        {
            long remaining = source.Length - source.Position;
            if (remaining > maxBytes)
            {
                throw new StorageValidationException(
                    $"Upload size exceeds the configured maximum of {maxBytes} bytes.");
            }

            if (remaining <= 0)
            {
                string emptyEtag = $"\"{Convert.ToHexStringLower(SHA256.HashData(ReadOnlySpan<byte>.Empty))}\"";
                return ([], emptyEtag);
            }

            if (remaining <= Array.MaxLength)
            {
                int expected = (int)remaining;
                byte[] exact = new byte[expected];
                int offset = 0;
                while (offset < expected)
                {
                    int read = await source.ReadAsync(exact.AsMemory(offset, expected - offset), cancellationToken);
                    if (read == 0)
                    {
                        break;
                    }

                    offset += read;
                }

                byte[] result = offset == expected ? exact : exact[..offset];
                string etag = $"\"{Convert.ToHexStringLower(SHA256.HashData(result))}\"";
                return (result, etag);
            }
        }

        using MemoryStream memory = new();
        (_, string streamEtag) = await CopyBoundedWithHashAsync(source, memory, maxBytes, cancellationToken);
        return (memory.ToArray(), streamEtag);
    }
}
