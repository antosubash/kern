using System.Collections.Frozen;

namespace Kern.Storage.Uploads;

/// <summary>
/// Lightweight, zero-dependency magic-byte signature and extension compatibility checks
/// for common upload formats.
/// </summary>
public static class UploadMagicBytes
{
    public const int MaxInspectionBytes = 64;

    private static readonly FrozenDictionary<string, string[]> _contentTypeExtensions =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["image/png"] = [".png"],
            ["image/jpeg"] = [".jpg", ".jpeg"],
            ["image/gif"] = [".gif"],
            ["image/webp"] = [".webp"],
            ["application/pdf"] = [".pdf"],
            ["text/plain"] = [".txt"],
            ["text/csv"] = [".csv"],
            ["application/json"] = [".json"],
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly byte[] _pngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] _jpegSignature = [0xFF, 0xD8, 0xFF];
    private static readonly byte[] _gif87aSignature = "GIF87a"u8.ToArray();
    private static readonly byte[] _gif89aSignature = "GIF89a"u8.ToArray();
    private static readonly byte[] _riffSignature = "RIFF"u8.ToArray();
    private static readonly byte[] _webpSignature = "WEBP"u8.ToArray();
    private static readonly byte[] _pdfSignature = "%PDF-"u8.ToArray();
    private static readonly byte[] _elfSignature = [0x7F, 0x45, 0x4C, 0x46];
    private static readonly byte[] _utf8Bom = [0xEF, 0xBB, 0xBF];

    public static bool IsExtensionCompatibleWithContentType(string extension, string contentType)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(extension);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentType);

        if (string.Equals(contentType, "application/octet-stream", StringComparison.OrdinalIgnoreCase))
        {
            foreach (string[] mappedExtensions in _contentTypeExtensions.Values)
            {
                foreach (string mapped in mappedExtensions)
                {
                    if (string.Equals(extension, mapped, StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        if (!_contentTypeExtensions.TryGetValue(contentType, out string[]? allowedExtensions))
        {
            return true;
        }

        foreach (string allowed in allowedExtensions)
        {
            if (string.Equals(extension, allowed, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool TryValidate(ReadOnlySpan<byte> prefix, string contentType, out string? error)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentType);

        if (string.Equals(contentType, "image/png", StringComparison.OrdinalIgnoreCase))
        {
            return CheckSignature(prefix, _pngSignature, "File content does not match the declared image/png media type.", out error);
        }

        if (string.Equals(contentType, "image/jpeg", StringComparison.OrdinalIgnoreCase))
        {
            return CheckSignature(prefix, _jpegSignature, "File content does not match the declared image/jpeg media type.", out error);
        }

        if (string.Equals(contentType, "image/gif", StringComparison.OrdinalIgnoreCase))
        {
            if (prefix.StartsWith(_gif87aSignature) || prefix.StartsWith(_gif89aSignature))
            {
                error = null;
                return true;
            }

            error = "File content does not match the declared image/gif media type.";
            return false;
        }

        if (string.Equals(contentType, "image/webp", StringComparison.OrdinalIgnoreCase))
        {
            if (prefix.Length >= 12 &&
                prefix[..4].SequenceEqual(_riffSignature) &&
                prefix.Slice(8, 4).SequenceEqual(_webpSignature))
            {
                error = null;
                return true;
            }

            error = "File content does not match the declared image/webp media type.";
            return false;
        }

        if (string.Equals(contentType, "application/pdf", StringComparison.OrdinalIgnoreCase))
        {
            return CheckSignature(prefix, _pdfSignature, "File content does not match the declared application/pdf media type.", out error);
        }

        if (string.Equals(contentType, "application/json", StringComparison.OrdinalIgnoreCase))
        {
            return ValidateJsonPrefix(prefix, out error);
        }

        if (string.Equals(contentType, "text/plain", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(contentType, "text/csv", StringComparison.OrdinalIgnoreCase))
        {
            return ValidateTextPrefix(prefix, contentType, out error);
        }

        error = null;
        return true;
    }

    public static async Task<(bool IsValid, string? Error)> ValidateStreamPrefixAsync(
        Stream stream,
        string contentType,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        byte[] buffer = new byte[MaxInspectionBytes];
        int totalRead = 0;
        while (totalRead < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), cancellationToken);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
        }

        bool valid = TryValidate(buffer.AsSpan(0, totalRead), contentType, out string? error);
        return (valid, error);
    }

    private static bool CheckSignature(
        ReadOnlySpan<byte> prefix,
        ReadOnlySpan<byte> expected,
        string mismatchMessage,
        out string? error)
    {
        if (prefix.Length >= expected.Length && prefix[..expected.Length].SequenceEqual(expected))
        {
            error = null;
            return true;
        }

        error = mismatchMessage;
        return false;
    }

    private static bool ValidateJsonPrefix(ReadOnlySpan<byte> prefix, out string? error)
    {
        ReadOnlySpan<byte> span = TrimBomAndWhitespace(prefix);
        if (span.IsEmpty || HasBinarySignatureOrNull(prefix))
        {
            error = "File content does not match the declared application/json media type.";
            return false;
        }

        byte first = span[0];
        bool looksJson = first is (byte)'{' or (byte)'[' or (byte)'"' or (byte)'-'
            || first is >= (byte)'0' and <= (byte)'9'
            || MatchesJsonLiteral(span, "true"u8)
            || MatchesJsonLiteral(span, "false"u8)
            || MatchesJsonLiteral(span, "null"u8);

        if (!looksJson)
        {
            error = "File content does not match the declared application/json media type.";
            return false;
        }

        error = null;
        return true;
    }

    private static bool MatchesJsonLiteral(ReadOnlySpan<byte> span, ReadOnlySpan<byte> literal)
    {
        if (!span.StartsWith(literal))
        {
            return false;
        }

        if (span.Length == literal.Length)
        {
            return true;
        }

        byte next = span[literal.Length];
        return next is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or (byte)',' or (byte)']' or (byte)'}';
    }

    private static bool ValidateTextPrefix(ReadOnlySpan<byte> prefix, string contentType, out string? error)
    {
        if (HasBinarySignatureOrNull(prefix))
        {
            error = $"File content does not match the declared {contentType} media type.";
            return false;
        }

        error = null;
        return true;
    }

    private static ReadOnlySpan<byte> TrimBomAndWhitespace(ReadOnlySpan<byte> prefix)
    {
        if (prefix.StartsWith(_utf8Bom))
        {
            prefix = prefix[_utf8Bom.Length..];
        }

        int index = 0;
        while (index < prefix.Length && prefix[index] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            index++;
        }

        return prefix[index..];
    }

    private static bool HasBinarySignatureOrNull(ReadOnlySpan<byte> prefix)
    {
        if (prefix.IndexOf((byte)0x00) >= 0)
        {
            return true;
        }

        if (prefix.Length >= 2 && prefix[0] == (byte)'M' && prefix[1] == (byte)'Z')
        {
            return true;
        }

        return prefix.StartsWith(_elfSignature)
            || prefix.StartsWith(_pngSignature)
            || prefix.StartsWith(_jpegSignature)
            || prefix.StartsWith(_gif87aSignature)
            || prefix.StartsWith(_gif89aSignature)
            || prefix.StartsWith(_pdfSignature);
    }
}
