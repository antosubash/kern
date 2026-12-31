using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Net.Http.Headers;

namespace Kern.Core.Http;

/// <summary>
/// Minimal API endpoint filter extensions for automatic weak <c>ETag</c> generation and
/// RFC 9110 conditional <c>If-None-Match</c> -> <c>304 Not Modified</c> handling.
/// </summary>
public static class KernETagEndpointExtensions
{
    public const int DefaultMaxBufferBytes = 1_048_576;

    /// <summary>
    /// Computes a weak SHA-256 <c>ETag</c> (<c>W/"..."</c>) for <c>200 OK</c> <c>GET</c>/<c>HEAD</c>
    /// responses up to <paramref name="maxBufferBytes"/> without <c>Set-Cookie</c> headers, and
    /// short-circuits matching <c>If-None-Match</c> requests with <c>304 Not Modified</c>.
    /// </summary>
    public static RouteHandlerBuilder WithWeakETag(
        this RouteHandlerBuilder builder,
        int maxBufferBytes = DefaultMaxBufferBytes)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBufferBytes);
        return builder.AddEndpointFilter(new KernWeakETagFilter(maxBufferBytes));
    }

    public static RouteGroupBuilder WithWeakETag(
        this RouteGroupBuilder builder,
        int maxBufferBytes = DefaultMaxBufferBytes)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBufferBytes);
        return builder.AddEndpointFilter(new KernWeakETagFilter(maxBufferBytes));
    }

    internal static bool IsETagMatch(string ifNoneMatchHeader, string weakETag)
    {
        if (string.IsNullOrWhiteSpace(ifNoneMatchHeader))
        {
            return false;
        }

        ReadOnlySpan<char> header = ifNoneMatchHeader.AsSpan().Trim();
        if (header.Equals("*", StringComparison.Ordinal))
        {
            return true;
        }

        ReadOnlySpan<char> targetOpaque = StripWeakPrefix(weakETag.AsSpan());
        while (!header.IsEmpty)
        {
            int comma = header.IndexOf(',');
            ReadOnlySpan<char> token = comma >= 0 ? header[..comma].Trim() : header.Trim();
            header = comma >= 0 ? header[(comma + 1)..] : [];

            if (token.IsEmpty)
            {
                continue;
            }

            if (StripWeakPrefix(token).Equals(targetOpaque, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static ReadOnlySpan<char> StripWeakPrefix(ReadOnlySpan<char> tag) =>
        tag.StartsWith("W/", StringComparison.Ordinal) || tag.StartsWith("w/", StringComparison.Ordinal)
            ? tag[2..]
            : tag;

    private sealed class KernWeakETagFilter(int maxBufferBytes) : IEndpointFilter
    {
        public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
        {
            HttpContext httpContext = context.HttpContext;
            if (!HttpMethods.IsGet(httpContext.Request.Method) && !HttpMethods.IsHead(httpContext.Request.Method))
            {
                return await next(context);
            }

            object? result = await next(context);
            if (result is not IResult httpResult)
            {
                return result;
            }

            return new WeakETagResult(httpResult, maxBufferBytes);
        }
    }

    private sealed class WeakETagResult(IResult inner, int maxBufferBytes) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            Stream originalBody = httpContext.Response.Body;
            await using MemoryStream buffer = new();
            httpContext.Response.Body = buffer;

            try
            {
                await inner.ExecuteAsync(httpContext);
            }
            finally
            {
                httpContext.Response.Body = originalBody;
            }

            if (httpContext.Response.StatusCode != StatusCodes.Status200OK
                || httpContext.Response.Headers.ContainsKey(HeaderNames.SetCookie)
                || httpContext.Response.Headers.ContainsKey(HeaderNames.ETag)
                || buffer.Length > maxBufferBytes)
            {
                buffer.Position = 0;
                await buffer.CopyToAsync(originalBody, httpContext.RequestAborted);
                return;
            }

            byte[] hash = SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
            string etag = $"W/\"{Convert.ToHexStringLower(hash.AsSpan(0, 16))}\"";
            httpContext.Response.Headers.ETag = etag;

            string ifNoneMatch = httpContext.Request.Headers.IfNoneMatch.ToString();
            if (IsETagMatch(ifNoneMatch, etag))
            {
                httpContext.Response.StatusCode = StatusCodes.Status304NotModified;
                httpContext.Response.ContentLength = 0;
                return;
            }

            buffer.Position = 0;
            await buffer.CopyToAsync(originalBody, httpContext.RequestAborted);
        }
    }
}
