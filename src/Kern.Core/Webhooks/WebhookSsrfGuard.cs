using System.Net;
using System.Net.Sockets;

namespace Kern.Core.Webhooks;

/// <summary>
/// Exception thrown when an outgoing webhook connection targets a blocked IP address or range (SSRF protection).
/// Never includes secrets or full URL query strings in its message (Rule 14).
/// </summary>
public sealed class WebhookSsrfException : InvalidOperationException
{
    public WebhookSsrfException()
        : base("Outgoing webhook destination is blocked by SSRF protection.")
    {
    }

    public WebhookSsrfException(string message)
        : base(message)
    {
    }

    public WebhookSsrfException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Strict SSRF guard for outgoing webhook <see cref="HttpClient"/> connections.
/// Resolves DNS inside <see cref="SocketsHttpHandler.ConnectCallback"/>, rejects private, loopback,
/// link-local, cloud metadata, unspecified, multicast, reserved, and IPv4-mapped IPv6 variants,
/// connects directly to the validated <see cref="IPAddress"/> to eliminate DNS rebinding TOCTOU races,
/// and disables automatic HTTP redirects.
/// </summary>
public static class WebhookSsrfGuard
{
    /// <summary>
    /// Creates a hardened <see cref="SocketsHttpHandler"/> that disables redirects and cookies
    /// and validates every resolved IP address before opening a TCP socket.
    /// </summary>
    public static SocketsHttpHandler CreateSocketsHandler(
        bool allowPrivateNetworks = false,
        Func<string, CancellationToken, Task<IPAddress[]>>? dnsResolver = null) =>
        new()
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = async (context, cancellationToken) =>
            {
                string host = context.DnsEndPoint.Host;
                int port = context.DnsEndPoint.Port;

                IPAddress[] addresses = await ResolveAddressesAsync(host, dnsResolver, cancellationToken);
                if (addresses.Length == 0)
                {
                    throw new WebhookSsrfException("Webhook host did not resolve to any IP addresses.");
                }

                if (!allowPrivateNetworks)
                {
                    for (int i = 0; i < addresses.Length; i++)
                    {
                        if (IsBlockedAddress(addresses[i]))
                        {
                            throw new WebhookSsrfException(
                                "Webhook destination resolves to a blocked private, loopback, link-local, or reserved IP address.");
                        }
                    }
                }

                Exception? lastException = null;
                for (int i = 0; i < addresses.Length; i++)
                {
                    IPAddress candidate = addresses[i];
                    Socket socket = new(candidate.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                    {
                        NoDelay = true,
                    };

                    try
                    {
                        await socket.ConnectAsync(candidate, port, cancellationToken);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (Exception ex) when (ex is SocketException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
                    {
                        socket.Dispose();
                        lastException = ex;
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                }

                throw lastException ?? new SocketException((int)SocketError.HostNotFound);
            },
        };

    /// <summary>
    /// Returns <c>true</c> if <paramref name="address"/> belongs to a loopback, private, link-local,
    /// cloud metadata, unspecified, multicast, reserved, or IPv4-mapped blocked range.
    /// </summary>
    public static bool IsBlockedAddress(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);

        if (address.IsIPv4MappedToIPv6)
        {
            return IsBlockedIPv4(address.MapToIPv4());
        }

        return address.AddressFamily switch
        {
            AddressFamily.InterNetwork => IsBlockedIPv4(address),
            AddressFamily.InterNetworkV6 => IsBlockedIPv6(address),
            _ => true,
        };
    }

    private static bool IsBlockedIPv4(IPAddress address)
    {
        Span<byte> bytes = stackalloc byte[4];
        if (!address.TryWriteBytes(bytes, out int written) || written != 4)
        {
            return true;
        }

        byte b0 = bytes[0];
        byte b1 = bytes[1];
        byte b2 = bytes[2];

        // 0.0.0.0/8 (unspecified / "this network")
        if (b0 == 0)
        {
            return true;
        }

        // 10.0.0.0/8 (RFC 1918 private)
        if (b0 == 10)
        {
            return true;
        }

        // 100.64.0.0/10 (RFC 6598 CGNAT / shared address space)
        if (b0 == 100 && b1 >= 64 && b1 <= 127)
        {
            return true;
        }

        // 127.0.0.0/8 (loopback)
        if (b0 == 127)
        {
            return true;
        }

        // 169.254.0.0/16 (link-local & cloud metadata 169.254.169.254)
        if (b0 == 169 && b1 == 254)
        {
            return true;
        }

        // 172.16.0.0/12 (RFC 1918 private)
        if (b0 == 172 && b1 >= 16 && b1 <= 31)
        {
            return true;
        }

        // 192.0.0.0/24 (IETF protocol assignments)
        if (b0 == 192 && b1 == 0 && b2 == 0)
        {
            return true;
        }

        // 192.168.0.0/16 (RFC 1918 private)
        if (b0 == 192 && b1 == 168)
        {
            return true;
        }

        // 198.18.0.0/15 (benchmarking)
        if (b0 == 198 && (b1 == 18 || b1 == 19))
        {
            return true;
        }

        // 224.0.0.0/4 (multicast) and 240.0.0.0/4 (reserved + 255.255.255.255 broadcast)
        return b0 >= 224;
    }

    private static bool IsBlockedIPv6(IPAddress address)
    {
        if (address.Equals(IPAddress.IPv6Any) ||
            address.Equals(IPAddress.IPv6Loopback) ||
            address.IsIPv6LinkLocal ||
            address.IsIPv6SiteLocal ||
            address.IsIPv6Multicast)
        {
            return true;
        }

        Span<byte> bytes = stackalloc byte[16];
        if (!address.TryWriteBytes(bytes, out int written) || written != 16)
        {
            return true;
        }

        // fc00::/7 (RFC 4193 unique local addresses)
        if ((bytes[0] & 0xFE) == 0xFC)
        {
            return true;
        }

        // ::/96 deprecated IPv4-compatible IPv6 addresses
        if (IsAllZero(bytes[..12]))
        {
            IPAddress embedded = new(bytes[12..16]);
            return IsBlockedIPv4(embedded);
        }

        // 64:ff9b::/96 (RFC 6052 well-known NAT64 prefix)
        if (bytes[0] == 0x00 && bytes[1] == 0x64 && bytes[2] == 0xFF && bytes[3] == 0x9B && IsAllZero(bytes[4..12]))
        {
            IPAddress embedded = new(bytes[12..16]);
            return IsBlockedIPv4(embedded);
        }

        // 64:ff9b:1::/48 (RFC 8215 local-use NAT64 prefix)
        if (bytes[0] == 0x00 && bytes[1] == 0x64 && bytes[2] == 0xFF && bytes[3] == 0x9B &&
            bytes[4] == 0x00 && bytes[5] == 0x01)
        {
            return true;
        }

        // 2001:0000::/32 (Teredo)
        if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x00 && bytes[3] == 0x00)
        {
            return true;
        }

        // 2002::/16 (6to4 embedding IPv4 in bytes 2..5)
        if (bytes[0] == 0x20 && bytes[1] == 0x02)
        {
            IPAddress embedded = new(bytes[2..6]);
            return IsBlockedIPv4(embedded);
        }

        return false;
    }

    private static bool IsAllZero(ReadOnlySpan<byte> span)
    {
        for (int i = 0; i < span.Length; i++)
        {
            if (span[i] != 0)
            {
                return false;
            }
        }

        return true;
    }

    private static async Task<IPAddress[]> ResolveAddressesAsync(
        string host,
        Func<string, CancellationToken, Task<IPAddress[]>>? dnsResolver,
        CancellationToken cancellationToken)
    {
        ReadOnlySpan<char> normalizedHost = host.AsSpan().Trim();
        if (normalizedHost.Length >= 2 && normalizedHost[0] == '[' && normalizedHost[^1] == ']')
        {
            normalizedHost = normalizedHost[1..^1];
        }

        if (IPAddress.TryParse(normalizedHost, out IPAddress? literalAddress))
        {
            return [literalAddress];
        }

        if (dnsResolver is not null)
        {
            return await dnsResolver(host, cancellationToken);
        }

        return await Dns.GetHostAddressesAsync(host, cancellationToken);
    }
}
