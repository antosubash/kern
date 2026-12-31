using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;

namespace Kern.Core.Security;

/// <summary>
/// Provides access to the per-request 128-bit cryptographic CSP nonce stored in <see cref="HttpContext.Items"/>.
/// </summary>
public interface IKernCspNonceAccessor
{
    string? GetNonce(HttpContext httpContext);
}

/// <summary>
/// Per-request CSP nonce generator and <see cref="HttpContext.Items"/> accessor (Rule 9: zero global mutable state).
/// </summary>
public sealed class KernCspNonce : IKernCspNonceAccessor
{
    private const int _nonceByteLength = 16;
    private static readonly object _itemsKey = new();

    public string? GetNonce(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        return Get(httpContext);
    }

    public static string Generate()
    {
        Span<byte> bytes = stackalloc byte[_nonceByteLength];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes);
    }

    public static string? Get(HttpContext? httpContext)
    {
        if (httpContext is null)
        {
            return null;
        }

        return httpContext.Items.TryGetValue(_itemsKey, out object? value)
            ? value as string
            : null;
    }

    public static void Set(HttpContext httpContext, string nonce)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentException.ThrowIfNullOrWhiteSpace(nonce);
        httpContext.Items[_itemsKey] = nonce;
    }
}
