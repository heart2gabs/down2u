using System.Net;
using System.Net.Sockets;

namespace UniversalVideoDownloader.Core.Services;

/// <summary>
/// Validates hostnames and resolved IP addresses to ensure outbound media requests
/// only reach publicly routable internet endpoints (blocking SSRF and DNS rebinding).
/// </summary>
public static class PublicNetworkAddress
{
    public static bool IsAllowedHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return false;

        var normalized = host.Trim().Trim('[', ']').TrimEnd('.');
        if (string.IsNullOrWhiteSpace(normalized))
            return false;

        if (normalized.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            normalized.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            normalized.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
            normalized.EndsWith(".internal", StringComparison.OrdinalIgnoreCase) ||
            normalized.EndsWith(".home.arpa", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (IPAddress.TryParse(normalized, out var ip))
        {
            return IsAllowed(ip);
        }

        // Reject single-label hostnames (e.g. intranet machine names without a TLD)
        return normalized.Contains('.', StringComparison.Ordinal);
    }

    public static bool IsAllowed(IPAddress address)
    {
        if (address is null)
            return false;

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address))
            return false;

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            if (b.Length != 4)
                return false;

            // 0.0.0.0/8 (Current network / unspecified)
            if (b[0] == 0) return false;
            // 10.0.0.0/8 (RFC 1918 Private)
            if (b[0] == 10) return false;
            // 100.64.0.0/10 (RFC 6598 Shared / CGNAT)
            if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return false;
            // 127.0.0.0/8 (Loopback)
            if (b[0] == 127) return false;
            // 169.254.0.0/16 (Link-local & cloud metadata)
            if (b[0] == 169 && b[1] == 254) return false;
            // 172.16.0.0/12 (RFC 1918 Private)
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return false;
            // 192.0.0.0/24 (IETF Protocol Assignments)
            if (b[0] == 192 && b[1] == 0 && b[2] == 0) return false;
            // 192.0.2.0/24 (TEST-NET-1)
            if (b[0] == 192 && b[1] == 0 && b[2] == 2) return false;
            // 192.168.0.0/16 (RFC 1918 Private)
            if (b[0] == 192 && b[1] == 168) return false;
            // 198.18.0.0/15 (Benchmarking)
            if (b[0] == 198 && (b[1] == 18 || b[1] == 19)) return false;
            // 198.51.100.0/24 (TEST-NET-2)
            if (b[0] == 198 && b[1] == 51 && b[2] == 100) return false;
            // 203.0.113.0/24 (TEST-NET-3)
            if (b[0] == 203 && b[1] == 0 && b[2] == 113) return false;
            // 224.0.0.0/4 (Multicast) & 240.0.0.0/4 (Reserved / Broadcast)
            if (b[0] >= 224) return false;

            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.Equals(IPAddress.IPv6Any) ||
                address.Equals(IPAddress.IPv6None) ||
                address.IsIPv6LinkLocal ||
                address.IsIPv6SiteLocal ||
                address.IsIPv6Multicast ||
                address.IsIPv6UniqueLocal)
            {
                return false;
            }

            var b = address.GetAddressBytes();
            if (b.Length != 16)
                return false;

            // fc00::/7 (Unique Local Address)
            if ((b[0] & 0xFE) == 0xFC) return false;
            // fe80::/10 (Link-local) & fec0::/10 (Site-local)
            if (b[0] == 0xFE && (b[1] & 0xC0) is 0x80 or 0xC0) return false;
            // ff00::/8 (Multicast)
            if (b[0] == 0xFF) return false;
            // 2001:db8::/32 (Documentation)
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0D && b[3] == 0xB8) return false;
            // 2001:0000::/32 (Teredo IPv4 tunneling) (P2-12)
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] == 0x00) return false;
            // 2002::/16 (6to4 IPv4 embedding, e.g. 2002:7f00:0001::1) (P2-12)
            if (b[0] == 0x20 && b[1] == 0x02) return false;
            // 64:ff9b::/96 (NAT64 well-known) and 64:ff9b:1::/48 (NAT64 local-use) (P2-12)
            if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xFF && b[3] == 0x9B) return false;
            // 100::/64 (Discard-Only RFC 6666)
            if (b[0] == 0x01 && b[1] == 0x00 && b[2] == 0x00 && b[3] == 0x00 &&
                b[4] == 0x00 && b[5] == 0x00 && b[6] == 0x00 && b[7] == 0x00) return false;
            // ::/96 and ::ffff:0:0/96 (IPv4-compatible / reserved)
            var allFirst12Zero = true;
            for (var i = 0; i < 12; i++)
            {
                if (b[i] != 0) { allFirst12Zero = false; break; }
            }
            if (allFirst12Zero) return false;

            return true;
        }

        return false;
    }
}
