using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace DualSync.Core;

public sealed record DiscoveredHost(string Name, IPAddress Address, int Port);

/// <summary>
/// Finds DualSync hosts on the local network without any extra port: the client sends a Discover datagram to the
/// subnet broadcast address(es) on the normal DualSync port and every host that is running answers with an Offer.
/// (Plain UDP broadcast was chosen over mDNS because it needs no Bonjour/Windows service and works on every home router.)
/// Routers with "AP/client isolation" or guest networks block it - then use the manual address.
/// </summary>
public static class HostDiscovery
{
    /// <summary>255.255.255.255 plus the directed broadcast address of every active IPv4 interface.</summary>
    public static List<IPAddress> DefaultTargets()
    {
        var list = new List<IPAddress> { IPAddress.Broadcast };
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask == null) continue;
                var ip = ua.Address.GetAddressBytes();
                var mask = ua.IPv4Mask.GetAddressBytes();
                var b = new byte[4];
                for (int i = 0; i < 4; i++) b[i] = (byte)(ip[i] | ~mask[i]);
                var addr = new IPAddress(b);
                if (!list.Contains(addr)) list.Add(addr);
            }
        }
        return list;
    }

    /// <summary>
    /// Blocks for about timeoutMs and returns every host that answered. With no explicit targets it probes the IPv4 broadcast
    /// addresses (IPv4 socket, exactly as always) AND the IPv6 "all nodes" multicast address ff02::1 on every adapter (a separate
    /// IPv6 socket) - the latter works on a fresh cable at once, before Windows has assigned any 169.254 address.
    /// </summary>
    public static List<DiscoveredHost> Scan(int port = Protocol.DefaultPort, int timeoutMs = 1500, IEnumerable<IPAddress>? targets = null)
    {
        var found = new Dictionary<string, DiscoveredHost>();
        var v4 = new List<IPAddress>();
        var v6 = new List<IPAddress>();
        if (targets == null) v4 = DefaultTargets();
        else foreach (var t in targets) (t.AddressFamily == AddressFamily.InterNetworkV6 ? v6 : v4).Add(t);
        var multicastIfs = targets == null && Net.V6Available ? Ipv6Interfaces() : new List<int>();

        Socket? s4 = null, s6 = null;
        var socks = new List<Socket>();
        try
        {
            if (v4.Count > 0)
            {
                s4 = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                s4.EnableBroadcast = true;
                s4.Bind(new IPEndPoint(IPAddress.Any, 0));
                HostStreamer.DisableConnReset(s4);
                socks.Add(s4);
            }
            if ((v6.Count > 0 || multicastIfs.Count > 0) && Net.V6Available)
            {
                try
                {
                    s6 = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
                    s6.DualMode = false;
                    s6.Bind(new IPEndPoint(IPAddress.IPv6Any, 0));
                    HostStreamer.DisableConnReset(s6);
                    socks.Add(s6);
                }
                catch { s6?.Dispose(); s6 = null; }
            }

            var probe = new byte[16];
            int len = Protocol.WriteDiscover(probe, (uint)Random.Shared.NextInt64(1, uint.MaxValue));
            byte[] allNodes = IPAddress.Parse("ff02::1").GetAddressBytes();

            void SendAll()
            {
                if (s4 != null)
                    foreach (var t in v4)
                        try { s4.SendTo(probe, 0, len, SocketFlags.None, new IPEndPoint(t, port)); } catch (SocketException) { }
                if (s6 != null)
                {
                    foreach (var t in v6)
                        try { s6.SendTo(probe, 0, len, SocketFlags.None, new IPEndPoint(t, port)); } catch (SocketException) { }
                    foreach (int ifIndex in multicastIfs)
                        try
                        {
                            s6.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.MulticastInterface, ifIndex);
                            s6.SendTo(probe, 0, len, SocketFlags.None, new IPEndPoint(new IPAddress(allNodes, ifIndex), port));
                        }
                        catch (SocketException) { }
                }
            }

            SendAll();
            bool resent = false;
            var rx = new byte[512];
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs && socks.Count > 0)
            {
                if (!resent && sw.ElapsedMilliseconds > timeoutMs / 2) { SendAll(); resent = true; } // broadcasts can be lost: ask twice
                var ready = new List<Socket>(socks);
                try { Socket.Select(ready, null, null, 50_000); } catch (SocketException) { break; }
                foreach (var sock in ready)
                {
                    EndPoint remote = new IPEndPoint(sock.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
                    int n;
                    try { n = sock.ReceiveFrom(rx, ref remote); } catch (SocketException) { continue; }
                    if (Protocol.TryParseOffer(rx.AsSpan(0, n), out var p, out _, out var name))
                    {
                        var ip = ((IPEndPoint)remote).Address;
                        found[$"{ip}:{p}"] = new DiscoveredHost(name, ip, p);
                    }
                }
            }
        }
        finally
        {
            s4?.Dispose();
            s6?.Dispose();
        }
        return found.Values.ToList();
    }

    static List<int> Ipv6Interfaces()
    {
        var res = new List<int>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                if (!ni.Supports(NetworkInterfaceComponent.IPv6)) continue;
                int idx = ni.GetIPProperties().GetIPv6Properties().Index;
                if (idx > 0 && !res.Contains(idx)) res.Add(idx);
            }
            catch { /* adapter without IPv6 properties */ }
        }
        return res;
    }
}
