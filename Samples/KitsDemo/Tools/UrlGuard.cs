using System.Net;
using System.Net.Sockets;

namespace KitsDemo.Tools;

/// <summary>
/// Anti-SSRF for <c>web_fetch</c>: only http(s), no credentials in the URL, and no address that is loopback, private, link-local,
/// multicast or reserved. The check runs on the URL (<see cref="CheckAsync"/>) and again on the address the socket really connects
/// to (<see cref="ConnectAsync"/>), so a DNS answer that changes between the two (rebinding) does not get through.
/// </summary>
public static class UrlGuard
{
    /// <summary>True for an address a model-driven fetch must never reach.</summary>
    public static bool IsBlocked(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
        {
            return true;
        }

        byte[] b = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            return b[0] == 0
                || b[0] == 10
                || (b[0] == 100 && b[1] is >= 64 and <= 127)   // carrier-grade NAT
                || b[0] == 127
                || (b[0] == 169 && b[1] == 254)                // link-local, cloud metadata
                || (b[0] == 172 && b[1] is >= 16 and <= 31)
                || (b[0] == 192 && b[1] == 0 && b[2] == 0)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 198 && b[1] is 18 or 19)           // benchmarking
                || b[0] >= 224;                                // multicast, reserved, broadcast
        }

        return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || ip.IsIPv6UniqueLocal || ip.IsIPv6Teredo;
    }

    /// <summary>The reason the URL must not be fetched, or null when it may be.</summary>
    public static async Task<string?> CheckAsync(Uri uri, CancellationToken ct)
    {
        if (uri.Scheme is not ("http" or "https"))
        {
            return "only http and https URLs are allowed";
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return "URLs with credentials are not allowed";
        }

        string host = uri.DnsSafeHost;
        if (IPAddress.TryParse(host, out IPAddress? literal))
        {
            return IsBlocked(literal) ? $"the address {literal} is private, loopback or link-local" : null;
        }

        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
        {
            return $"the host {host} is local";
        }

        try
        {
            IPAddress[] addresses = await Dns.GetHostAddressesAsync(host, ct);
            if (addresses.Length == 0)
            {
                return $"the host {host} does not resolve";
            }

            return addresses.FirstOrDefault(IsBlocked) is { } bad ? $"the host {host} resolves to a private address ({bad})" : null;
        }
        catch (SocketException)
        {
            return $"the host {host} does not resolve";
        }
    }

    /// <summary>Socket connect that refuses blocked addresses: <c>SocketsHttpHandler.ConnectCallback</c>.</summary>
    public static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        IPAddress[] addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct);
        IPAddress[] allowed = [.. addresses.Where(a => !IsBlocked(a))];
        if (allowed.Length == 0 || allowed.Length != addresses.Length)
        {
            throw new HttpRequestException($"Blocked: {context.DnsEndPoint.Host} resolves to a private, loopback or link-local address.");
        }

        Socket socket = new(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(allowed, context.DnsEndPoint.Port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
