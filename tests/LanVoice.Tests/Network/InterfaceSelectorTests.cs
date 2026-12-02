using System.Net;
using LanVoice.Core.Network;

namespace LanVoice.Tests.Network;

public class InterfaceSelectorTests
{
    [Fact]
    public void Select_PrefersRadmin26SubnetOverXrayTunnelAndWifi()
    {
        var candidates = new[]
        {
            new NetworkInterfaceCandidate("xray-tun", "Wintun Userspace Tunnel", IPAddress.Parse("10.0.0.1"), true, false),
            new NetworkInterfaceCandidate("Беспроводная сеть", "Intel Wi-Fi 6", IPAddress.Parse("192.168.0.23"), true, false),
            new NetworkInterfaceCandidate("Radmin VPN", "Famatech Radmin VPN Ethernet Adapter", IPAddress.Parse("26.142.88.15"), true, false),
            new NetworkInterfaceCandidate("Loopback", "Loopback Pseudo-Interface 1", IPAddress.Loopback, true, true),
        };

        var result = InterfaceSelector.Select(candidates);

        Assert.True(result.IsRadminDetected);
        Assert.Equal("26.142.88.15", result.Recommended.Address.ToString());
        Assert.True(result.Recommended.IsRadmin);
        Assert.Equal("26.142.88.15", result.Options[0].Address.ToString());
        Assert.True(result.Options.Single(o => o.InterfaceName == "xray-tun").IsTunnelWarning);
    }

    [Fact]
    public void Select_FallsBackToLanOverTunnelAndLoopbackWhenRadminAbsent()
    {
        var candidates = new[]
        {
            new NetworkInterfaceCandidate("xray-tun", "Wintun Userspace Tunnel", IPAddress.Parse("10.0.0.1"), true, false),
            new NetworkInterfaceCandidate("Беспроводная сеть", "Intel Wi-Fi 6", IPAddress.Parse("192.168.0.23"), true, false),
            new NetworkInterfaceCandidate("Offline Adapter", "Disconnected NIC", IPAddress.Parse("192.168.1.50"), false, false),
            new NetworkInterfaceCandidate("Loopback", "Loopback Pseudo-Interface 1", IPAddress.Loopback, true, true),
        };

        var result = InterfaceSelector.Select(candidates);

        Assert.False(result.IsRadminDetected);
        Assert.Equal("192.168.0.23", result.Recommended.Address.ToString());
        Assert.DoesNotContain(result.Options, o => o.Address.ToString() == "192.168.1.50");
        Assert.Equal("127.0.0.1", result.Options[^2].Address.ToString());
        Assert.Equal("10.0.0.1", result.Options[^1].Address.ToString());
    }

    [Fact]
    public void Select_FallsBackToLoopbackWhenNoPhysicalOrRadminUp()
    {
        var result = InterfaceSelector.Select(Array.Empty<NetworkInterfaceCandidate>());

        Assert.False(result.IsRadminDetected);
        Assert.Single(result.Options);
        Assert.Equal(IPAddress.Loopback, result.Recommended.Address);
    }
}

public class InterfacePickTests
{
    [Fact]
    public void PickFor_PrefersExactThenRealNetworkOverTunnel()
    {
        var wifi = new LanVoice.Core.Network.NetworkEndpointOption("wifi", "Wi-Fi", System.Net.IPAddress.Parse("10.212.181.10"), false, false);
        var tun = new LanVoice.Core.Network.NetworkEndpointOption("tun", "xray-tun", System.Net.IPAddress.Parse("10.0.0.1"), false, true);
        var loop = new LanVoice.Core.Network.NetworkEndpointOption("lo", "Loopback", System.Net.IPAddress.Loopback, false, false);
        var radmin = new LanVoice.Core.Network.NetworkEndpointOption("radmin", "Radmin", System.Net.IPAddress.Parse("26.5.6.7"), true, false);
        var all = new[] { tun, wifi, loop, radmin };

        Assert.Same(tun, LanVoice.Core.Network.InterfaceSelector.PickFor(System.Net.IPAddress.Parse("10.0.0.1"), all));
        Assert.Same(loop, LanVoice.Core.Network.InterfaceSelector.PickFor(System.Net.IPAddress.Loopback, all));
        Assert.Same(radmin, LanVoice.Core.Network.InterfaceSelector.PickFor(System.Net.IPAddress.Parse("26.100.1.2"), all));
        Assert.Same(wifi, LanVoice.Core.Network.InterfaceSelector.PickFor(System.Net.IPAddress.Parse("10.99.1.1"), all));
        Assert.Null(LanVoice.Core.Network.InterfaceSelector.PickFor(System.Net.IPAddress.Parse("8.8.8.8"), all));
    }
}
