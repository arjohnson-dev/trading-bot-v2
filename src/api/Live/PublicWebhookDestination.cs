using System.Net;
using System.Net.Sockets;

/// <summary>Restricts self-registered callbacks to public HTTPS destinations.</summary>
public static class PublicWebhookDestination
{
    /// <summary>Validates and canonicalizes a public callback URL without resolving DNS.</summary>
    public static bool TryParse(string? value, out Uri? uri)
    {
        uri = null;
        if (value is null || value.Length > 2048 || !Uri.TryCreate(value, UriKind.Absolute, out var candidate)
            || candidate.Scheme != "https" || candidate.Port != 443 || candidate.IsLoopback
            || candidate.UserInfo.Length != 0 || candidate.Query.Length != 0 || candidate.Fragment.Length != 0
            || candidate.Host.EndsWith('.') || candidate.Host.Contains('%')) return false;
        string host = candidate.IdnHost.Trim('[', ']');
        if (IPAddress.TryParse(host, out var address) ? !IsPublicAddress(address) : !host.Contains('.')) return false;
        uri = candidate;
        return true;
    }

    /// <summary>Rejects private, loopback, link-local, multicast, reserved, and documentation addresses.</summary>
    public static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) return IsPublicAddress(address.MapToIPv4());
        byte[] bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            int a = bytes[0], b = bytes[1], c = bytes[2];
            return a is not (0 or 10 or 127) && a < 224
                && !(a == 100 && b is >= 64 and <= 127)
                && !(a == 169 && b == 254) && !(a == 172 && b is >= 16 and <= 31)
                && !(a == 192 && (b == 168 || (b == 0 && c is 0 or 2) || (b == 88 && c == 99)))
                && !(a == 198 && (b is 18 or 19 || (b == 51 && c == 100)))
                && !(a == 203 && b == 0 && c == 113);
        }
        if (address.AddressFamily != AddressFamily.InterNetworkV6 || address.ScopeId != 0) return false;
        // Only global unicast; exclude IANA special-purpose, documentation, and 6to4 ranges.
        return (bytes[0] & 0xe0) == 0x20
            && !(bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] <= 1)
            && !(bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0d && bytes[3] == 0xb8)
            && !(bytes[0] == 0x20 && bytes[1] == 0x02)
            && !(bytes[0] == 0x3f && bytes[1] == 0xff && (bytes[2] & 0xf0) == 0);
    }

    /// <summary>Creates a transport that rechecks DNS at connection time and pins the validated address.</summary>
    public static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        MaxResponseHeadersLength = 16,
        MaxConnectionsPerServer = 2,
        PooledConnectionLifetime = TimeSpan.FromMinutes(1),
        ConnectCallback = async (context, token) =>
        {
            var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, token);
            if (context.DnsEndPoint.Port != 443 || addresses.Length == 0 || addresses.Any(address => !IsPublicAddress(address)))
                throw new HttpRequestException("Webhook destination must resolve only to public addresses.");
            foreach (var address in addresses)
            {
                var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(address, 443), token);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch (SocketException) { socket.Dispose(); }
                catch { socket.Dispose(); throw; }
            }
            throw new HttpRequestException("Webhook destination could not be reached.");
        }
    };
}
