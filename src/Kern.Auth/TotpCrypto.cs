using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Kern.Auth;

/// <summary>
/// RFC 4226 / RFC 6238 HMAC-SHA1 TOTP, RFC 4648 Base32, provisioning URI, and recovery code helpers.
/// Uses <see cref="CryptographicOperations.FixedTimeEquals(ReadOnlySpan{byte}, ReadOnlySpan{byte})"/> for code comparison and CSPRNG generation.
/// </summary>
public static class TotpCrypto
{
    public const int DefaultSecretByteLength = 20;
    private const string _base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
    private const string _recoveryAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    private const int _recoveryCodeGroups = 4;
    private const int _recoveryCodeGroupLength = 4;
    private const int _maxCodeInputLength = 16;
    private const int _maxRecoveryCodeInputLength = 64;

    public static byte[] GenerateSecret(int byteLength = DefaultSecretByteLength)
    {
        if (byteLength is < 16 or > 64)
        {
            throw new ArgumentOutOfRangeException(nameof(byteLength), "TOTP secret length must be between 16 and 64 bytes.");
        }

        return RandomNumberGenerator.GetBytes(byteLength);
    }

    public static long GetTimeStep(DateTimeOffset timestamp, int periodSeconds = KernAuthDefaults.DefaultTotpPeriodSeconds)
    {
        if (periodSeconds <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(periodSeconds), "TOTP period must be positive.");
        }

        long unixSeconds = timestamp.ToUnixTimeSeconds();
        return unixSeconds >= 0
            ? unixSeconds / periodSeconds
            : (unixSeconds - (periodSeconds - 1)) / periodSeconds;
    }

    public static string ComputeCode(
        ReadOnlySpan<byte> secret,
        long timeStep,
        int digits = KernAuthDefaults.DefaultTotpDigits)
    {
        if (secret.IsEmpty)
        {
            throw new ArgumentException("TOTP secret must not be empty.", nameof(secret));
        }

        if (digits is < 6 or > 8)
        {
            throw new ArgumentOutOfRangeException(nameof(digits), "TOTP digits must be between 6 and 8.");
        }

        Span<byte> counterBytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counterBytes, timeStep);

        Span<byte> hmac = stackalloc byte[HMACSHA1.HashSizeInBytes];
        // RFC 6238 / RFC 4226 TOTP interoperability mandates HMAC-SHA1 by default across authenticator apps.
#pragma warning disable CA5350
        _ = HMACSHA1.HashData(secret, counterBytes, hmac);
#pragma warning restore CA5350

        int offset = hmac[^1] & 0x0F;
        int binaryCode =
            ((hmac[offset] & 0x7F) << 24)
            | (hmac[offset + 1] << 16)
            | (hmac[offset + 2] << 8)
            | hmac[offset + 3];

        int modulus = digits switch
        {
            6 => 1_000_000,
            7 => 10_000_000,
            8 => 100_000_000,
            _ => throw new ArgumentOutOfRangeException(nameof(digits)),
        };

        int otp = binaryCode % modulus;
        return otp.ToString(CultureInfo.InvariantCulture).PadLeft(digits, '0');
    }

    public static bool TryFindMatchingTimeStep(
        ReadOnlySpan<byte> secret,
        string? candidateCode,
        DateTimeOffset now,
        int allowedDriftSteps,
        out long matchedTimeStep,
        int digits = KernAuthDefaults.DefaultTotpDigits,
        int periodSeconds = KernAuthDefaults.DefaultTotpPeriodSeconds)
    {
        matchedTimeStep = 0;

        if (!TryNormalizeTotpCode(candidateCode, digits, out string normalizedCode))
        {
            return false;
        }

        if (allowedDriftSteps is < 0 or > 2)
        {
            throw new ArgumentOutOfRangeException(nameof(allowedDriftSteps), "Allowed drift steps must be between 0 and 2.");
        }

        long currentStep = GetTimeStep(now, periodSeconds);
        Span<byte> candidateBytes = stackalloc byte[digits];
        _ = Encoding.ASCII.GetBytes(normalizedCode, candidateBytes);

        Span<byte> expectedBytes = stackalloc byte[digits];
        bool matched = false;
        long bestStep = 0;

        // Evaluate the full drift window without short-circuiting to reduce timing side channels.
        for (int offset = -allowedDriftSteps; offset <= allowedDriftSteps; offset++)
        {
            long step = currentStep + offset;
            string expected = ComputeCode(secret, step, digits);
            _ = Encoding.ASCII.GetBytes(expected, expectedBytes);

            if (CryptographicOperations.FixedTimeEquals(candidateBytes, expectedBytes))
            {
                matched = true;
                bestStep = step;
            }
        }

        if (matched)
        {
            matchedTimeStep = bestStep;
        }

        return matched;
    }

    public static bool TryNormalizeTotpCode(
        string? candidateCode,
        int expectedDigits,
        out string normalizedCode)
    {
        normalizedCode = string.Empty;
        if (string.IsNullOrEmpty(candidateCode) || candidateCode.Length > _maxCodeInputLength)
        {
            return false;
        }

        Span<char> buffer = stackalloc char[expectedDigits];
        int written = 0;

        foreach (char ch in candidateCode)
        {
            if (ch is ' ' or '-')
            {
                continue;
            }

            if (ch < '0' || ch > '9' || written >= expectedDigits)
            {
                return false;
            }

            buffer[written++] = ch;
        }

        if (written != expectedDigits)
        {
            return false;
        }

        normalizedCode = new string(buffer);
        return true;
    }

    public static string EncodeBase32(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return string.Empty;
        }

        int outputLength = ((data.Length * 8) + 4) / 5;
        return string.Create(outputLength, data.ToArray(), static (span, bytes) =>
        {
            int buffer = bytes[0];
            int next = 1;
            int bitsLeft = 8;
            int index = 0;

            while (bitsLeft > 0 || next < bytes.Length)
            {
                if (bitsLeft < 5)
                {
                    if (next < bytes.Length)
                    {
                        buffer = (buffer << 8) | bytes[next++];
                        bitsLeft += 8;
                    }
                    else
                    {
                        int pad = 5 - bitsLeft;
                        buffer <<= pad;
                        bitsLeft += pad;
                    }
                }

                int value = (buffer >> (bitsLeft - 5)) & 0x1F;
                bitsLeft -= 5;
                span[index++] = _base32Alphabet[value];
            }
        });
    }

    public static byte[] DecodeBase32(string encoded)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(encoded);

        int bitBuffer = 0;
        int bitsLeft = 0;
        List<byte> result = new((encoded.Length * 5) / 8);

        foreach (char rawChar in encoded)
        {
            if (rawChar is '=' or ' ' or '-')
            {
                continue;
            }

            char ch = char.ToUpperInvariant(rawChar);
            int value = _base32Alphabet.IndexOf(ch, StringComparison.Ordinal);
            if (value < 0)
            {
                throw new FormatException("Input is not valid Base32.");
            }

            bitBuffer = (bitBuffer << 5) | value;
            bitsLeft += 5;

            if (bitsLeft >= 8)
            {
                bitsLeft -= 8;
                result.Add((byte)((bitBuffer >> bitsLeft) & 0xFF));
            }
        }

        return [.. result];
    }

    public static Uri BuildProvisioningUri(
        string issuer,
        string accountName,
        ReadOnlySpan<byte> secret,
        int digits = KernAuthDefaults.DefaultTotpDigits,
        int periodSeconds = KernAuthDefaults.DefaultTotpPeriodSeconds)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(issuer);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountName);
        if (issuer.Contains(':', StringComparison.Ordinal) || issuer.Any(char.IsControl))
        {
            throw new ArgumentException("Issuer must not contain ':' or control characters.", nameof(issuer));
        }

        if (accountName.Any(char.IsControl))
        {
            throw new ArgumentException("Account name must not contain control characters.", nameof(accountName));
        }

        if (secret.IsEmpty)
        {
            throw new ArgumentException("TOTP secret must not be empty.", nameof(secret));
        }

        string base32Secret = EncodeBase32(secret);
        string encodedIssuer = Uri.EscapeDataString(issuer.Trim());
        string encodedAccount = Uri.EscapeDataString(accountName.Trim());
        string label = $"{encodedIssuer}:{encodedAccount}";

        return new Uri(
            $"otpauth://totp/{label}?secret={base32Secret}&issuer={encodedIssuer}&algorithm=SHA1&digits={digits}&period={periodSeconds}");
    }

    public static IReadOnlyList<string> GenerateRecoveryCodes(int count = KernAuthDefaults.DefaultRecoveryCodeCount)
    {
        if (count is < 1 or > 32)
        {
            throw new ArgumentOutOfRangeException(nameof(count), "Recovery code count must be between 1 and 32.");
        }

        int totalLength = (_recoveryCodeGroups * _recoveryCodeGroupLength) + (_recoveryCodeGroups - 1);
        HashSet<string> unique = new(StringComparer.Ordinal);
        List<string> codes = new(count);

        while (codes.Count < count)
        {
            string code = string.Create(totalLength, _recoveryAlphabet, static (span, alphabet) =>
            {
                int pos = 0;
                for (int group = 0; group < _recoveryCodeGroups; group++)
                {
                    if (group > 0)
                    {
                        span[pos++] = '-';
                    }

                    for (int i = 0; i < _recoveryCodeGroupLength; i++)
                    {
                        span[pos++] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
                    }
                }
            });

            if (unique.Add(code))
            {
                codes.Add(code);
            }
        }

        return codes;
    }

    public static bool TryHashRecoveryCode(string? candidateCode, out string codeHash)
    {
        codeHash = string.Empty;
        if (string.IsNullOrEmpty(candidateCode) || candidateCode.Length > _maxRecoveryCodeInputLength)
        {
            return false;
        }

        const int expectedChars = _recoveryCodeGroups * _recoveryCodeGroupLength;
        Span<char> normalized = stackalloc char[expectedChars];
        int written = 0;

        foreach (char rawChar in candidateCode)
        {
            if (rawChar is ' ' or '-')
            {
                continue;
            }

            if (char.IsControl(rawChar))
            {
                return false;
            }

            char ch = char.ToUpperInvariant(rawChar);
            if (!_recoveryAlphabet.Contains(ch, StringComparison.Ordinal) || written >= expectedChars)
            {
                return false;
            }

            normalized[written++] = ch;
        }

        if (written != expectedChars)
        {
            return false;
        }

        Span<byte> utf8Bytes = stackalloc byte[expectedChars];
        _ = Encoding.ASCII.GetBytes(normalized, utf8Bytes);
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        _ = SHA256.HashData(utf8Bytes, hash);
        codeHash = Convert.ToHexStringLower(hash);
        return true;
    }

    public static string HashNormalizedRecoveryCode(string recoveryCode)
    {
        if (!TryHashRecoveryCode(recoveryCode, out string hash))
        {
            throw new ArgumentException("Recovery code format is invalid.", nameof(recoveryCode));
        }

        return hash;
    }
}
