using System.Net;
using System.Net.Sockets;

namespace AshServer.Auth;

/// <summary>
/// SSRF-hardened HTTP utility for outbound fetches initiated by agent tools or HTTP plugins.
/// - Validates URL scheme (http/https only) and rejects cloud metadata hosts.
/// - Validates resolved socket IP addresses at connect time via SocketsHttpHandler.ConnectCallback
///   (defeating DNS rebinding TOCTOU and IPv4-mapped IPv6 bypasses like ::ffff:127.0.0.1).
/// - Disables automatic redirects and validates every 3xx Location hop before following.
/// </summary>
public static class SafeHttpClient
{
    private static readonly HashSet<string> BlockedHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "169.254.169.254",
        "metadata.google.internal",
        "metadata.goog",
        "100.100.100.200"
    };

    public static bool IsPrivateOrReservedAddress(IPAddress ip, bool allowLoopback = false)
    {
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();

        if (IPAddress.IsLoopback(ip))
            return !allowLoopback;

        if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
            return true;

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            if (b[0] == 0) return true;                                     // 0.0.0.0/8 ("this" network / local)
            if (b[0] == 10) return true;                                    // 10.0.0.0/8 RFC1918
            if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return true;      // 100.64.0.0/10 CGNAT / Tailscale / NetBird
            if (b[0] == 127) return !allowLoopback;                         // 127.0.0.0/8 loopback
            if (b[0] == 169 && b[1] == 254) return true;                    // 169.254.0.0/16 link-local / cloud metadata
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;       // 172.16.0.0/12 RFC1918
            if (b[0] == 192 && b[1] == 0 && b[2] == 0) return true;         // 192.0.0.0/24 IETF protocol assignments
            if (b[0] == 192 && b[1] == 168) return true;                    // 192.168.0.0/16 RFC1918
            if (b[0] == 198 && (b[1] == 18 || b[1] == 19)) return true;     // 198.18.0.0/15 benchmarking
            if (b[0] >= 224) return true;                                   // Multicast / reserved / broadcast
            return false;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast)
                return true;
            var b = ip.GetAddressBytes();
            if ((b[0] & 0xFE) == 0xFC) return true;                         // fc00::/7 ULA
            if (b[0] == 0xFE && (b[1] & 0xC0) == 0x80) return true;         // fe80::/10 link-local
            if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xFF && b[3] == 0x9B) return true; // NAT64 well-known prefix
            return false;
        }

        return true;
    }

    public static async Task<(bool Allowed, Uri? Uri, string? Reason)> ValidateUrlAsync(
        string? url,
        bool allowLoopback = false,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url))
            return (false, null, "URL is empty.");

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return (false, null, "URL is not a valid absolute URI.");

        if (!string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
            return (false, null, $"Unsupported URI scheme '{uri.Scheme}'. Only http and https are allowed.");

        var host = uri.Host.Trim();
        if (string.IsNullOrEmpty(host))
            return (false, null, "URL host is empty.");

        if (BlockedHosts.Contains(host))
            return (false, null, $"Host '{host}' is blocked.");

        if (uri.IsLoopback && !allowLoopback)
            return (false, null, "Loopback addresses are blocked.");

        if (IPAddress.TryParse(host, out var literalIp))
        {
            if (IsPrivateOrReservedAddress(literalIp, allowLoopback))
                return (false, null, $"Target IP '{literalIp}' is a private/reserved address.");
            return (true, uri, null);
        }

        try
        {
            var ips = await Dns.GetHostAddressesAsync(host, ct);
            if (ips.Length == 0)
                return (false, null, $"Host '{host}' did not resolve to any IP address.");

            foreach (var ip in ips)
            {
                if (IsPrivateOrReservedAddress(ip, allowLoopback))
                    return (false, null, $"Host '{host}' resolved to private/reserved IP '{ip}'.");
            }
            return (true, uri, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, null, $"DNS resolution failed for '{host}': {ex.Message}");
        }
    }

    public static HttpClient CreateClient(TimeSpan timeout, bool allowLoopback = false)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = async (ctx, ct) =>
            {
                var host = ctx.DnsEndPoint.Host;
                if (BlockedHosts.Contains(host))
                    throw new HttpRequestException($"Blocked SSRF target host '{host}'.");

                IPAddress[] addresses = IPAddress.TryParse(host, out var literal)
                    ? [literal]
                    : await Dns.GetHostAddressesAsync(host, ct);

                if (addresses.Length == 0)
                    throw new HttpRequestException($"No DNS addresses resolved for '{host}'.");

                foreach (var addr in addresses)
                {
                    if (IsPrivateOrReservedAddress(addr, allowLoopback))
                        throw new HttpRequestException($"Blocked connection to private/reserved address '{addr}' for host '{host}'.");
                }

                Exception? lastError = null;
                foreach (var addr in addresses)
                {
                    var socket = new Socket(addr.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    try
                    {
                        await socket.ConnectAsync(addr, ctx.DnsEndPoint.Port, ct);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (Exception ex)
                    {
                        socket.Dispose();
                        lastError = ex;
                    }
                }

                throw lastError ?? new HttpRequestException($"Failed to connect to '{host}'.");
            }
        };

        return new HttpClient(handler) { Timeout = timeout };
    }

    public static async Task<HttpResponseMessage> SendFollowingSafeRedirectsAsync(
        HttpClient client,
        Uri initialUri,
        Func<Uri, HttpRequestMessage> requestFactory,
        bool allowLoopback = false,
        int maxRedirects = 3,
        CancellationToken ct = default)
    {
        var currentUri = initialUri;
        for (int hop = 0; hop <= maxRedirects; hop++)
        {
            var (allowed, validated, reason) = await ValidateUrlAsync(currentUri.ToString(), allowLoopback, ct);
            if (!allowed || validated == null)
                throw new HttpRequestException($"Blocked URL '{currentUri}': {reason}");

            using var req = requestFactory(validated);
            var resp = await client.SendAsync(req, ct);

            var code = (int)resp.StatusCode;
            if (code is 301 or 302 or 303 or 307 or 308 && resp.Headers.Location != null)
            {
                var nextUri = resp.Headers.Location.IsAbsoluteUri
                    ? resp.Headers.Location
                    : new Uri(validated, resp.Headers.Location);
                resp.Dispose();
                currentUri = nextUri;
                continue;
            }

            return resp;
        }

        throw new HttpRequestException($"Too many redirects (>{maxRedirects}).");
    }
}
