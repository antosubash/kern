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
        byte[] buffer = new byte[_bufferSize];
        long total = 0;

        using IncrementalHash hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        while (true)
        {
            int read = await source.ReadAsync(buffer, cancellationToken);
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

    internal static async Task<(byte[] Bytes, string ETag)> ReadAllBoundedWithHashAsync(
        Stream source,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        using MemoryStream memory = new();
        (_, string etag) = await CopyBoundedWithHashAsync(source, memory, maxBytes, cancellationToken);
        return (memory.ToArray(), etag);
    }
}
