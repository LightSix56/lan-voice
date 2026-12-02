using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using LanVoice.Core.Audio;
using LanVoice.Core.Session;

namespace LanVoice.Core.Network;

/// <summary>A room seen on the network (from its host's broadcast beacon).</summary>
public sealed record RoomAnnouncement(string HostNickname, IPAddress Address, int Port, int ProtocolVersion, int Participants)
{
    public bool IsCompatible => ProtocolVersion == AudioConstants.ProtocolVersion;
    public string Endpoint => $"{Address}:{Port}";
}

internal sealed record BeaconPayload(string App, int Version, string Host, int Port, int Participants);

/// <summary>
/// Host side: periodically broadcasts "there is a LanVoice room here" on the room's network
/// (directed broadcast of the chosen interface, e.g. 26.255.255.255 for Radmin VPN).
/// </summary>
public sealed class RoomBeacon : IAsyncDisposable
{
    public const int DefaultDiscoveryPort = 7778;
    internal const string AppTag = "LanVoiceRoom";

    private readonly UdpClient _udp;
    private readonly IReadOnlyList<IPEndPoint> _targets;
    private readonly int _roomPort;
    private readonly Func<(string HostNickname, int Participants)> _describe;
    private readonly CancellationTokenSource _cts = new();
    private readonly TimeSpan _interval;
    private Task? _loop;

    public RoomBeacon(IPAddress bindAddress, IReadOnlyList<IPEndPoint> targets, int roomPort,
        Func<(string HostNickname, int Participants)> describe, TimeSpan? interval = null)
    {
        _targets = targets;
        _roomPort = roomPort;
        _describe = describe;
        _interval = interval ?? TimeSpan.FromSeconds(2);
        _udp = new UdpClient(new IPEndPoint(bindAddress, 0)) { EnableBroadcast = true };
    }

    /// <summary>Beacon targets for a room bound to <paramref name="localAddress"/>: the subnet's directed broadcast.</summary>
    public static IReadOnlyList<IPEndPoint> DefaultTargets(IPAddress localAddress, int discoveryPort = DefaultDiscoveryPort)
    {
        if (IPAddress.IsLoopback(localAddress))
            return [new IPEndPoint(IPAddress.Loopback, discoveryPort)];

        var broadcast = GetDirectedBroadcast(localAddress);
        return broadcast != null
            ? [new IPEndPoint(broadcast, discoveryPort)]
            : [new IPEndPoint(IPAddress.Broadcast, discoveryPort)];
    }

    public static IPAddress? GetDirectedBroadcast(IPAddress localAddress)
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            foreach (var ua in nic.GetIPProperties().UnicastAddresses)
            {
                if (!ua.Address.Equals(localAddress) || ua.IPv4Mask == null)
                    continue;
                byte[] ip = localAddress.GetAddressBytes();
                byte[] mask = ua.IPv4Mask.GetAddressBytes();
                if (mask.All(b => b == 0))
                    return null;
                var bcast = new byte[4];
                for (int i = 0; i < 4; i++)
                    bcast[i] = (byte)(ip[i] | ~mask[i]);
                return new IPAddress(bcast);
            }
        }
        return null;
    }

    public void Start() => _loop ??= Task.Run(LoopAsync);

    private async Task LoopAsync()
    {
        var token = _cts.Token;
        while (!token.IsCancellationRequested)
        {
            try
            {
                var (nick, participants) = _describe();
                var payload = JsonSerializer.SerializeToUtf8Bytes(
                    new BeaconPayload(AppTag, AudioConstants.ProtocolVersion, nick, _roomPort, participants));
                foreach (var target in _targets)
                {
                    try { await _udp.SendAsync(payload, target, token).ConfigureAwait(false); }
                    catch (SocketException) { /* network down for a moment */ }
                }
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }

            try { await Task.Delay(_interval, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        if (_loop != null)
        {
            try { await _loop.ConfigureAwait(false); } catch { }
        }
        _udp.Dispose();
        _cts.Dispose();
    }
}

/// <summary>
/// Client side: listens for room beacons. Rooms not heard from for <see cref="ExpireAfter"/> disappear.
/// Several LanVoice instances on one PC can listen at once (shared port).
/// </summary>
public sealed class RoomListener : IAsyncDisposable
{
    public static readonly TimeSpan ExpireAfter = TimeSpan.FromSeconds(7);

    private readonly UdpClient _udp;
    private readonly CancellationTokenSource _cts = new();
    private readonly Dictionary<string, (RoomAnnouncement Room, DateTime SeenUtc)> _rooms = new();
    private readonly object _sync = new();
    private Task? _loop;

    public RoomListener(int port = RoomBeacon.DefaultDiscoveryPort, IPAddress? bindAddress = null)
    {
        _udp = new UdpClient { ExclusiveAddressUse = false, EnableBroadcast = true };
        _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _udp.Client.Bind(new IPEndPoint(bindAddress ?? IPAddress.Any, port));
    }

    /// <summary>Raised (on a background thread) whenever the set of visible rooms changes.</summary>
    public event Action? RoomsChanged;

    public IReadOnlyList<RoomAnnouncement> Rooms
    {
        get
        {
            lock (_sync)
            {
                Prune(DateTime.UtcNow);
                return _rooms.Values.Select(v => v.Room).OrderBy(r => r.HostNickname, StringComparer.CurrentCultureIgnoreCase).ToList();
            }
        }
    }

    public void Start() => _loop ??= Task.Run(LoopAsync);

    private async Task LoopAsync()
    {
        var token = _cts.Token;
        using var pruneTimer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        var pruneTask = Task.Run(async () =>
        {
            try
            {
                while (await pruneTimer.WaitForNextTickAsync(token).ConfigureAwait(false))
                {
                    bool changed;
                    lock (_sync)
                        changed = Prune(DateTime.UtcNow);
                    if (changed)
                        RoomsChanged?.Invoke();
                }
            }
            catch (OperationCanceledException) { }
        });

        try
        {
            while (!token.IsCancellationRequested)
            {
                UdpReceiveResult result;
                try { result = await _udp.ReceiveAsync(token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (SocketException) { continue; }

                var room = TryParse(result.Buffer, result.RemoteEndPoint.Address);
                if (room == null)
                    continue;

                bool isNew;
                lock (_sync)
                {
                    string key = room.Endpoint;
                    isNew = !_rooms.TryGetValue(key, out var old) || old.Room != room;
                    _rooms[key] = (room, DateTime.UtcNow);
                }
                if (isNew)
                    RoomsChanged?.Invoke();
            }
        }
        finally
        {
            try { await pruneTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
    }

    public static RoomAnnouncement? TryParse(byte[] data, IPAddress sender)
    {
        if (data.Length is < 10 or > 1024)
            return null;
        try
        {
            var p = JsonSerializer.Deserialize<BeaconPayload>(data);
            if (p == null || p.App != RoomBeacon.AppTag || p.Port is < 1 or > 65535)
                return null;
            string nick = RoomServer.NormalizeNickname(p.Host, "Комната");
            return new RoomAnnouncement(nick, sender, p.Port, p.Version, Math.Clamp(p.Participants, 0, 999));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private bool Prune(DateTime now)
    {
        var stale = _rooms.Where(kv => now - kv.Value.SeenUtc > ExpireAfter).Select(kv => kv.Key).ToList();
        foreach (var key in stale)
            _rooms.Remove(key);
        return stale.Count > 0;
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _udp.Dispose();
        if (_loop != null)
        {
            try { await _loop.ConfigureAwait(false); } catch { }
        }
        _cts.Dispose();
    }
}
