using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace DualSync.Core;

public enum LinkKind
{
    None,          // no usable network
    WiFi,          // only Wi-Fi (or other non-cable) connectivity
    WiredNetwork,  // Ethernet into a router/switch (has a default gateway); the other laptop may still be on Wi-Fi
    DirectCable,   // Ethernet with an address but no gateway: a laptop-to-laptop cable
    CablePending,  // Ethernet link is up but Windows has not given it an address yet (can take up to a minute)
}

public sealed record AdapterInfo(
    string Name, string Description, bool IsUp, bool IsWired, bool IsWireless, bool IsVirtual,
    IReadOnlyList<(IPAddress Address, bool Preferred)> IPv4, bool HasGateway,
    IReadOnlyList<(IPAddress Address, bool Preferred)>? IPv6LinkLocal = null);

public sealed record LinkSnapshot(LinkKind Kind, string Adapter, string Address, bool IcsSuspected, string IcsAdapter);

/// <summary>
/// READ-ONLY inspection of the PC's network adapters. DualSync never changes an adapter, IP address, DNS, DHCP, route or sharing
/// setting - this class only looks, so the app can show "connected by cable" and warn the user about problems that Windows itself
/// caused. (The self-test scans the source tree and fails if code that could change such settings is ever added.)
/// </summary>
public static class NetLink
{
    /// <summary>The fixed address Windows assigns to the "private" side of Internet Connection Sharing / Mobile Hotspot.</summary>
    public static readonly IPAddress IcsAddress = IPAddress.Parse("192.168.137.1");

    static readonly string[] VirtualMarkers =
    {
        "virtual", "vethernet", "vmware", "virtualbox", "hyper-v", "wsl", "tap-", "tap ", "tunnel", "vpn", "bluetooth", "loopback",
        "npcap", "wintun", "wireguard", "zerotier", "tailscale", "docker", "pseudo", "teredo", "isatap", "6to4", "miniport"
    };

    public static bool LooksVirtual(string name, string description)
    {
        string s = (name + " " + description).ToLowerInvariant();
        foreach (var m in VirtualMarkers) if (s.Contains(m)) return true;
        return false;
    }

    public static LinkSnapshot Classify(IEnumerable<AdapterInfo> adapters)
    {
        var list = adapters.ToList();

        // Windows' own sharing feature puts 192.168.137.1 on the adapter it shares TO. On a real adapter that is the state that
        // leaves a PC without IPv4 internet, so report it. (A hotspot's own virtual adapter is expected and not reported.)
        string icsAdapter = "";
        foreach (var a in list)
            if (!a.IsVirtual && a.IPv4.Any(x => x.Address.Equals(IcsAddress))) { icsAdapter = a.Name; break; }

        var usable = list.Where(a => a.IsUp && !a.IsVirtual).ToList();
        var wired = usable.Where(a => a.IsWired).ToList();
        static bool V4(AdapterInfo a) => a.IPv4.Any(x => x.Preferred);
        static bool V6(AdapterInfo a) => a.IPv6LinkLocal != null && a.IPv6LinkLocal.Any(x => x.Preferred);

        // A cable with no gateway and any usable address is a direct laptop-to-laptop link. The IPv6 link-local address (fe80::) exists
        // within about a second of plugging in, long before Windows hands out a 169.254 address, so the link is usable immediately.
        var direct = wired.FirstOrDefault(a => !a.HasGateway && (V4(a) || V6(a)));
        if (direct != null)
        {
            string addr = V4(direct)
                ? direct.IPv4.Where(x => x.Preferred).Select(x => x.Address).OrderByDescending(IsLinkLocal).First().ToString()
                : direct.IPv6LinkLocal!.First(x => x.Preferred).Address.ToString();
            return new LinkSnapshot(LinkKind.DirectCable, direct.Name, addr, icsAdapter.Length > 0, icsAdapter);
        }

        var pending = wired.FirstOrDefault(a => !V4(a) && !V6(a));
        if (pending != null)
            return new LinkSnapshot(LinkKind.CablePending, pending.Name, "", icsAdapter.Length > 0, icsAdapter);

        var network = wired.FirstOrDefault(a => a.HasGateway && V4(a));
        if (network != null)
            return new LinkSnapshot(LinkKind.WiredNetwork, network.Name, network.IPv4.First(x => x.Preferred).Address.ToString(), icsAdapter.Length > 0, icsAdapter);

        var wifi = usable.FirstOrDefault(a => a.IsWireless && a.IPv4.Any(x => x.Preferred));
        if (wifi != null)
            return new LinkSnapshot(LinkKind.WiFi, wifi.Name, wifi.IPv4.First(x => x.Preferred).Address.ToString(), icsAdapter.Length > 0, icsAdapter);

        var other = usable.FirstOrDefault(a => a.IPv4.Any(x => x.Preferred));
        if (other != null)
            return new LinkSnapshot(LinkKind.WiFi, other.Name, other.IPv4.First(x => x.Preferred).Address.ToString(), icsAdapter.Length > 0, icsAdapter);

        return new LinkSnapshot(LinkKind.None, "", "", icsAdapter.Length > 0, icsAdapter);
    }

    static bool IsLinkLocal(IPAddress a)
    {
        var b = a.GetAddressBytes();
        return b.Length == 4 && b[0] == 169 && b[1] == 254;
    }

    public static List<AdapterInfo> ReadAdapters()
    {
        var res = new List<AdapterInfo>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
                var t = ni.NetworkInterfaceType;
                if (t == NetworkInterfaceType.Loopback || t == NetworkInterfaceType.Tunnel) continue;
                var props = ni.GetIPProperties();
                var v4 = new List<(IPAddress, bool)>();
                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.Address.Equals(IPAddress.Any)) continue;
                    bool preferred = true;
                    // Windows reports whether the address is still being checked for duplicates (a fresh 169.254 address is tentative for a few seconds)
                    if (OperatingSystem.IsWindows())
                        try { preferred = ua.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Preferred; } catch { }
                    v4.Add((ua.Address, preferred));
                }
                var v6 = new List<(IPAddress, bool)>();
                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetworkV6 || !ua.Address.IsIPv6LinkLocal) continue;
                    bool pref = true;
                    if (OperatingSystem.IsWindows())
                        try { pref = ua.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Preferred; } catch { }
                    v6.Add((ua.Address, pref));
                }
                bool gateway = props.GatewayAddresses.Any(g => !g.Address.Equals(IPAddress.Any) && !g.Address.Equals(IPAddress.IPv6Any));
                bool wired = t == NetworkInterfaceType.Ethernet || t == NetworkInterfaceType.GigabitEthernet ||
                             t == NetworkInterfaceType.FastEthernetT || t == NetworkInterfaceType.FastEthernetFx;
                bool wireless = t == NetworkInterfaceType.Wireless80211;
                res.Add(new AdapterInfo(ni.Name, ni.Description, ni.OperationalStatus == OperationalStatus.Up, wired, wireless,
                    LooksVirtual(ni.Name, ni.Description), v4, gateway, v6));
            }
            catch { /* an adapter vanished while being read */ }
        }
        return res;
    }

    public static LinkSnapshot Current() => Classify(ReadAdapters());

    /// <summary>Plain-text adapter table for the diagnostics report.</summary>
    public static string Describe(IEnumerable<AdapterInfo> adapters)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var a in adapters)
            sb.AppendLine($"  {a.Name} [{a.Description}] up={a.IsUp} wired={a.IsWired} wifi={a.IsWireless} virtual={a.IsVirtual} gateway={a.HasGateway} ipv4=" +
                          (a.IPv4.Count == 0 ? "none" : string.Join(",", a.IPv4.Select(x => x.Address + (x.Preferred ? "" : "(pending)")))) +
                          " ipv6ll=" + (a.IPv6LinkLocal == null || a.IPv6LinkLocal.Count == 0 ? "none" : string.Join(",", a.IPv6LinkLocal.Select(x => x.Address + (x.Preferred ? "" : "(pending)")))));
        return sb.ToString();
    }
}
