using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace LanVoice.Core.Network;

public sealed record NetworkInterfaceCandidate(
    string Name,
    string Description,
    IPAddress Address,
    bool IsUp,
    bool IsLoopback);

public sealed record NetworkEndpointOption(
    string DisplayName,
    string InterfaceName,
    IPAddress Address,
    bool IsRadmin,
    bool IsTunnelWarning);

public sealed record InterfaceSelectionResult(
    IReadOnlyList<NetworkEndpointOption> Options,
    NetworkEndpointOption Recommended,
    bool IsRadminDetected);

public static class InterfaceSelector
{
    private static readonly string[] TunnelKeywords =
    [
        "xray", "sing-box", "wintun", "wireguard", "utun", "openvpn", "nekoray", "clash", "v2ray", "tun"
    ];

    public static InterfaceSelectionResult DiscoverSystemInterfaces()
    {
        var candidates = new List<NetworkInterfaceCandidate>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            bool isUp = nic.OperationalStatus == OperationalStatus.Up;
            bool isLoopback = nic.NetworkInterfaceType == NetworkInterfaceType.Loopback;
            var ipProps = nic.GetIPProperties();
            foreach (var unicast in ipProps.UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                    continue;

                candidates.Add(new NetworkInterfaceCandidate(
                    nic.Name,
                    nic.Description,
                    unicast.Address,
                    isUp,
                    isLoopback));
            }
        }

        return Select(candidates);
    }

    public static InterfaceSelectionResult Select(IEnumerable<NetworkInterfaceCandidate> candidates)
    {
        var ranked = new List<(int Priority, NetworkEndpointOption Option)>();
        bool hasLoopback = false;

        foreach (var c in candidates)
        {
            if (!c.IsUp || c.Address.AddressFamily != AddressFamily.InterNetwork)
                continue;

            var bytes = c.Address.GetAddressBytes();
            if (bytes[0] == 169 && bytes[1] == 254)
                continue; // Skip APIPA link-local addresses

            bool isLoopback = c.IsLoopback || IPAddress.IsLoopback(c.Address);
            if (isLoopback)
                hasLoopback = true;

            bool isRadmin = !isLoopback && (
                bytes[0] == 26 ||
                c.Name.Contains("Radmin", StringComparison.OrdinalIgnoreCase) ||
                c.Description.Contains("Radmin", StringComparison.OrdinalIgnoreCase));

            bool isTunnel = !isRadmin && !isLoopback && IsKnownTunnel(c.Name, c.Description);
            bool isPrivateLan = !isRadmin && !isLoopback && !isTunnel && IsPrivateLan(bytes);

            int priority = isRadmin ? 0 : isPrivateLan ? 1 : isLoopback ? 2 : isTunnel ? 4 : 3;
            string tag = isRadmin ? "Radmin VPN" : isTunnel ? "Туннель — не рекомендуется" : isLoopback ? "Локальный тест" : c.Name;
            string displayName = $"{tag} ({c.Address}) — {c.Name}";

            ranked.Add((priority, new NetworkEndpointOption(
                displayName,
                c.Name,
                c.Address,
                isRadmin,
                isTunnel)));
        }

        if (!hasLoopback)
        {
            ranked.Add((2, new NetworkEndpointOption(
                "Локальный тест (127.0.0.1) — Loopback",
                "Loopback",
                IPAddress.Loopback,
                false,
                false)));
        }

        var ordered = ranked
            .OrderBy(r => r.Priority)
            .ThenBy(r => r.Option.Address.ToString(), StringComparer.Ordinal)
            .Select(r => r.Option)
            .ToList();

        var recommended = ordered[0];
        return new InterfaceSelectionResult(ordered, recommended, ordered.Any(o => o.IsRadmin));
    }

    /// <summary>True if <paramref name="remote"/> is on the same IPv4 subnet as the local address (by the adapter's mask).</summary>
    public static bool IsSameSubnet(IPAddress local, IPAddress remote)
    {
        if (local.AddressFamily != AddressFamily.InterNetwork || remote.AddressFamily != AddressFamily.InterNetwork)
            return false;

        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            foreach (var ua in nic.GetIPProperties().UnicastAddresses)
            {
                if (!ua.Address.Equals(local) || ua.IPv4Mask == null)
                    continue;
                byte[] l = local.GetAddressBytes(), r = remote.GetAddressBytes(), m = ua.IPv4Mask.GetAddressBytes();
                for (int i = 0; i < 4; i++)
                {
                    if ((l[i] & m[i]) != (r[i] & m[i]))
                        return false;
                }
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Picks our address for talking to <paramref name="remote"/>: the same address (room on this PC),
    /// then an adapter on the same subnet, then any adapter whose first octet matches (e.g. 26.x Radmin).
    /// Tunnel adapters lose ties, so a VPN tunnel never wins over the real network.
    /// </summary>
    public static NetworkEndpointOption? PickFor(IPAddress remote, IEnumerable<NetworkEndpointOption> options)
    {
        var list = options.ToList();
        if (IPAddress.IsLoopback(remote))
            return list.FirstOrDefault(o => IPAddress.IsLoopback(o.Address));

        return list.FirstOrDefault(o => o.Address.Equals(remote))
               ?? list.Where(o => IsSameSubnet(o.Address, remote)).OrderBy(o => o.IsTunnelWarning).FirstOrDefault()
               ?? list.Where(o => !IPAddress.IsLoopback(o.Address) && o.Address.GetAddressBytes()[0] == remote.GetAddressBytes()[0])
                      .OrderBy(o => o.IsTunnelWarning).FirstOrDefault();
    }

    private static bool IsKnownTunnel(string name, string description)
    {
        foreach (var kw in TunnelKeywords)
        {
            if (name.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                description.Contains(kw, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsPrivateLan(byte[] b) =>
        b[0] == 10 ||
        (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
        (b[0] == 192 && b[1] == 168);
}
