using System.Net;
using System.Net.Sockets;
using System.Text;
using LanVoice.Core.Network;

namespace LanVoice.Tests.Network;

public class RoomDiscoveryTests
{
    private static int FreeUdpPort()
    {
        using var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)u.Client.LocalEndPoint!).Port;
    }

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException();
            await Task.Delay(30);
        }
    }

    [Fact]
    public async Task Beacon_IsDiscovered_ByTwoListenersOnSamePort()
    {
        int port = FreeUdpPort();
        await using var l1 = new RoomListener(port, IPAddress.Loopback);
        await using var l2 = new RoomListener(port, IPAddress.Loopback);
        l1.Start();
        l2.Start();

        int participants = 3;
        await using var beacon = new RoomBeacon(IPAddress.Loopback, [new IPEndPoint(IPAddress.Loopback, port)], 7777,
            () => ("Даня", participants), TimeSpan.FromMilliseconds(100));
        beacon.Start();

        // On Windows a unicast datagram reaches only one of the sockets sharing the port;
        // real beacons are broadcasts, which reach all of them. At least one must see it here.
        await WaitUntil(() => l1.Rooms.Count + l2.Rooms.Count >= 1);
        var room = l1.Rooms.Concat(l2.Rooms).First();
        Assert.Equal("Даня", room.HostNickname);
        Assert.Equal(7777, room.Port);
        Assert.Equal(IPAddress.Loopback, room.Address);
        Assert.True(room.IsCompatible);
        Assert.Equal(3, room.Participants);

        participants = 5;
        await WaitUntil(() => l1.Rooms.Concat(l2.Rooms).Any(r => r.Participants == 5));
    }

    [Fact]
    public void Garbage_And_ForeignPackets_AreIgnored()
    {
        Assert.Null(RoomListener.TryParse(Encoding.UTF8.GetBytes("hello world, not json"), IPAddress.Loopback));
        Assert.Null(RoomListener.TryParse(Encoding.UTF8.GetBytes("{\"App\":\"Other\",\"Version\":3,\"Host\":\"x\",\"Port\":1,\"Participants\":1}"), IPAddress.Loopback));
        Assert.Null(RoomListener.TryParse(Encoding.UTF8.GetBytes("{\"App\":\"LanVoiceRoom\",\"Version\":3,\"Host\":\"x\",\"Port\":0,\"Participants\":1}"), IPAddress.Loopback));
        var ok = RoomListener.TryParse(Encoding.UTF8.GetBytes("{\"App\":\"LanVoiceRoom\",\"Version\":2,\"Host\":\"\\u0000Вася\\n\",\"Port\":7777,\"Participants\":1}"), IPAddress.Parse("26.1.2.3"));
        Assert.NotNull(ok);
        Assert.Equal("Вася", ok!.HostNickname);
        Assert.False(ok.IsCompatible);
        Assert.Equal("26.1.2.3:7777", ok.Endpoint);
    }

    [Fact]
    public void DirectedBroadcast_ForLoopbackTargetsLoopback()
    {
        var targets = RoomBeacon.DefaultTargets(IPAddress.Loopback, 9999);
        Assert.Equal([new IPEndPoint(IPAddress.Loopback, 9999)], targets);
    }
}

public class RoomDiscoveryRealNetworkTests
{
    [Fact]
    public async Task DirectedBroadcast_OnRealInterface_IsHeardByListenerOnAnyAddress()
    {
        var local = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up &&
                        n.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(u => u.Address)
            .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && RoomBeacon.GetDirectedBroadcast(a) != null);
        if (local == null)
            return; // no network adapter: nothing to verify on this machine

        int port;
        using (var probe = new UdpClient(new IPEndPoint(IPAddress.Any, 0)))
            port = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;

        await using var listener = new RoomListener(port);
        listener.Start();
        await using var beacon = new RoomBeacon(local, RoomBeacon.DefaultTargets(local, port), 7777,
            () => ("Хост", 1), TimeSpan.FromMilliseconds(150));
        beacon.Start();

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (listener.Rooms.Count == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(50);

        var room = Assert.Single(listener.Rooms);
        Assert.Equal(local, room.Address);
    }
}
