using System;
using System.Net;
using System.Net.Sockets;

internal static class LocalEndpoint
{
    // Local inference may run on this PC or another device in the user's LAN.
    // Hostnames and public, link-local, multicast or unspecified addresses are not accepted.
    internal static bool Allowed(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri uri) ||
            (uri.Scheme != "http" && uri.Scheme != "https") ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || uri.Query.Length != 0) return false;
        if (uri.Host == "localhost") return true;
        if (!IsPrivateLiteralAddress(uri.Host)) return false;
        return true;
    }

    internal static bool IsPrivateLiteralAddress(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        string raw = host.Trim().Trim('[', ']');
        if (raw.IndexOf('%') >= 0) return false;
        IPAddress address;
        if (!IPAddress.TryParse(raw, out address)) return false;
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            string[] parts = raw.Split('.');
            if (parts.Length != 4 || address.ToString() != raw) return false;
            byte[] b = address.GetAddressBytes();
            return (b[0] == 127 && b[1] == 0 && b[2] == 0 && b[3] == 1) || b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168);
        }
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.Equals(IPAddress.IPv6Loopback) || address.Equals(IPAddress.IPv6Any)) return address.Equals(IPAddress.IPv6Loopback);
            if (address.IsIPv4MappedToIPv6) return false;
            byte[] b = address.GetAddressBytes();
            return b[0] == 0xfc || b[0] == 0xfd;
        }
        return false;
    }
}
