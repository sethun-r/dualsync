using System.Net;
using System.Net.Sockets;

namespace DualSync.Core;

/// <summary>
/// Address helpers. IPv4 and IPv6 use separate sockets (no "dual mode"): the IPv4 path is the long-proven one and is never affected by
/// IPv6. IPv6 link-local addresses (fe80::) exist on a cable the instant it is plugged in - no DHCP wait, no settings changed - which is
/// what makes a direct laptop-to-laptop cable connect immediately.
/// </summary>
public static class Net
{
    public static bool V6Available => Socket.OSSupportsIPv6;

    /// <summary>Address in the form people expect to read (unmaps ::ffff:a.b.c.d).</summary>
    public static IPAddress Display(IPAddress a) => a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a;

    public static string Format(IPEndPoint ep)
    {
        var a = Display(ep.Address);
        return a.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{a}]:{ep.Port}" : $"{a}:{ep.Port}";
    }

    /// <summary>Same peer? Compares address and port, ignoring IPv4-mapping and the IPv6 scope id.</summary>
    public static bool SameEndpoint(EndPoint? x, EndPoint? y)
    {
        if (x is not IPEndPoint a || y is not IPEndPoint b || a.Port != b.Port) return false;
        return a.Address.MapToIPv6().GetAddressBytes().AsSpan().SequenceEqual(b.Address.MapToIPv6().GetAddressBytes());
    }

    /// <summary>Splits "host", "host:port", "[ipv6]:port" or a bare IPv6 literal (which may end in %scope) into host and port.</summary>
    public static (string Host, int? Port) SplitHostPort(string text)
    {
        text = text.Trim();
        if (text.StartsWith("["))
        {
            int close = text.IndexOf(']');
            if (close > 0)
            {
                string host = text.Substring(1, close - 1);
                if (text.Length > close + 2 && text[close + 1] == ':' && int.TryParse(text.AsSpan(close + 2), out int p)) return (host, p);
                return (host, null);
            }
        }
        int colons = text.Count(c => c == ':');
        if (colons == 1)
        {
            int i = text.IndexOf(':');
            if (int.TryParse(text.AsSpan(i + 1), out int p)) return (text.Substring(0, i), p);
        }
        return (text, null);   // plain name / IPv4 / bare IPv6
    }

    /// <summary>True for addresses that only exist on a directly connected link (169.254.x.x or fe80::).</summary>
    public static bool IsLinkLocal(IPAddress a)
    {
        a = Display(a);
        if (a.AddressFamily == AddressFamily.InterNetworkV6) return a.IsIPv6LinkLocal;
        var b = a.GetAddressBytes();
        return b.Length == 4 && b[0] == 169 && b[1] == 254;
    }
}
