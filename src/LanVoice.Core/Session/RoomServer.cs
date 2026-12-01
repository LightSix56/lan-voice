using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using LanVoice.Core.Audio;
using LanVoice.Core.Protocol;

namespace LanVoice.Core.Session;

public sealed class RoomServer : ILocalServerBridge, IAsyncDisposable
{
    private sealed class ConnectedPeer
    {
        public required ushort PeerId { get; init; }
        public required uint SessionToken { get; init; }
        public required string Nickname { get; set; }
        public required bool IsHost { get; init; }
        public bool IsMuted { get; set; }
        public TcpClient? Tcp { get; init; }
        public NetworkStream? Stream { get; init; }
        public SemaphoreSlim WriteLock { get; } = new(1, 1);
        public IPEndPoint? UdpEndPoint { get; set; }
        public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;
        public Action<ControlMessage>? LocalControlSink { get; init; }
        public Action<VoicePacket>? LocalVoiceSink { get; init; }

        public PeerInfo ToPeerInfo() => new(PeerId, Nickname, IsHost, IsMuted);
    }

    private readonly IPAddress _bindAddress;
    private readonly int _requestedPort;
    private readonly ConcurrentDictionary<ushort, ConnectedPeer> _peers = new();
    private readonly object _idLock = new();
    private ushort _nextPeerId = 2;

    private TcpListener? _tcpListener;
    private UdpClient? _udpClient;
    private CancellationTokenSource? _cts;
    private Task? _tcpAcceptLoop;
    private Task? _udpReceiveLoop;
    private Task? _watchdogLoop;

    public RoomServer(IPAddress bindAddress, int port = AudioConstants.DefaultPort)
    {
        _bindAddress = bindAddress;
        _requestedPort = port;
    }

    public IPAddress BindAddress => _bindAddress;
    public int BoundPort { get; private set; }

    public Task StartAsync(CancellationToken ct = default)
    {
        if (_cts != null)
            throw new InvalidOperationException("Server already started.");

        ct.ThrowIfCancellationRequested();

        _tcpListener = new TcpListener(_bindAddress, _requestedPort);
        _tcpListener.Start();
        BoundPort = ((IPEndPoint)_tcpListener.LocalEndpoint).Port;

        try
        {
            _udpClient = new UdpClient(new IPEndPoint(_bindAddress, BoundPort));
            DisableUdpConnReset(_udpClient.Client);
        }
        catch
        {
            _tcpListener.Stop();
            _tcpListener = null;
            throw;
        }

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _tcpAcceptLoop = Task.Run(() => AcceptLoopAsync(token), token);
        _udpReceiveLoop = Task.Run(() => UdpReceiveLoopAsync(token), token);
        _watchdogLoop = Task.Run(() => WatchdogLoopAsync(token), token);
        return Task.CompletedTask;
    }

    public LocalJoinResult JoinLocal(string nickname, Action<ControlMessage> onControlMessage, Action<VoicePacket> onVoicePacket)
    {
        uint sessionToken = GenerateToken();
        var hostPeer = new ConnectedPeer
        {
            PeerId = 1,
            SessionToken = sessionToken,
            Nickname = string.IsNullOrWhiteSpace(nickname) ? "Хост" : nickname.Trim(),
            IsHost = true,
            LocalControlSink = onControlMessage,
            LocalVoiceSink = onVoicePacket
        };

        _peers[1] = hostPeer;
        var list = _peers.Values.Select(p => p.ToPeerInfo()).ToList();
        return new LocalJoinResult(1, sessionToken, list);
    }

    public void SendLocalControl(ControlMessage message)
    {
        if (!_peers.TryGetValue(1, out var hostPeer))
            return;

        if (message.Type == ControlMessageType.MuteState && message.IsMuted.HasValue)
        {
            hostPeer.IsMuted = message.IsMuted.Value;
            _ = BroadcastControlAsync(ControlMessage.CreatePeerMuteChanged(1, hostPeer.IsMuted), excludePeerId: 1);
        }
        else if (message.Type == ControlMessageType.Leave)
        {
            LeaveLocal();
        }
    }

    public void SendLocalVoice(VoicePacket packet)
    {
        if (packet.IsKeepalive)
            return;

        byte[] raw = new byte[AudioConstants.VoiceHeaderBytes + packet.OpusPayload.Length];
        VoicePacketCodec.Write(raw, 1, packet.SessionToken, packet.Sequence, packet.TimestampSamples, packet.OpusPayload.Span);
        ForwardVoiceToOthers(senderPeerId: 1, raw, packet);
    }

    public void LeaveLocal()
    {
        if (_peers.TryRemove(1, out _))
            _ = BroadcastControlAsync(ControlMessage.CreatePeerLeft(1), excludePeerId: 1);
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _tcpListener != null)
        {
            TcpClient client;
            try
            {
                client = await _tcpListener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { break; }

            client.NoDelay = true;
            _ = Task.Run(() => HandleTcpClientAsync(client, ct), ct);
        }
    }

    private async Task HandleTcpClientAsync(TcpClient tcp, CancellationToken ct)
    {
        ConnectedPeer? peer = null;
        try
        {
            await using var stream = tcp.GetStream();
            using var joinTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            joinTimeout.CancelAfter(TimeSpan.FromSeconds(5));

            var first = await ControlFraming.ReadAsync(stream, joinTimeout.Token).ConfigureAwait(false);
            if (first == null || first.Type != ControlMessageType.JoinRequest)
            {
                await TrySendRejected(stream, "Ожидался запрос входа (JoinRequest).", ct);
                return;
            }

            if (first.ProtocolVersion != AudioConstants.ProtocolVersion)
            {
                await TrySendRejected(stream, $"Несовместимая версия протокола: {first.ProtocolVersion}.", ct);
                return;
            }

            ushort peerId;
            lock (_idLock)
            {
                peerId = _nextPeerId++;
            }

            uint sessionToken = GenerateToken();
            string nick = string.IsNullOrWhiteSpace(first.Nickname) ? $"Участник {peerId}" : first.Nickname.Trim();

            peer = new ConnectedPeer
            {
                PeerId = peerId,
                SessionToken = sessionToken,
                Nickname = nick,
                IsHost = false,
                Tcp = tcp,
                Stream = stream
            };

            _peers[peerId] = peer;

            var allPeers = _peers.Values.OrderBy(p => p.PeerId).Select(p => p.ToPeerInfo()).ToList();
            await SendToPeerAsync(peer, ControlMessage.CreateJoinAccepted(peerId, sessionToken, allPeers), ct).ConfigureAwait(false);
            await BroadcastControlAsync(ControlMessage.CreatePeerJoined(peer.ToPeerInfo()), excludePeerId: peerId).ConfigureAwait(false);

            while (!ct.IsCancellationRequested)
            {
                var msg = await ControlFraming.ReadAsync(stream, ct).ConfigureAwait(false);
                if (msg == null)
                    break;

                peer.LastSeenUtc = DateTime.UtcNow;

                switch (msg.Type)
                {
                    case ControlMessageType.Ping:
                        await SendToPeerAsync(peer, ControlMessage.CreatePong(msg.ClientTicksMs ?? 0), ct).ConfigureAwait(false);
                        break;

                    case ControlMessageType.MuteState when msg.IsMuted.HasValue:
                        peer.IsMuted = msg.IsMuted.Value;
                        await BroadcastControlAsync(ControlMessage.CreatePeerMuteChanged(peer.PeerId, peer.IsMuted), excludePeerId: peer.PeerId).ConfigureAwait(false);
                        break;

                    case ControlMessageType.Leave:
                        return;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (SocketException) { }
        catch (InvalidDataException) { }
        finally
        {
            if (peer != null && _peers.TryRemove(peer.PeerId, out _))
                await BroadcastControlAsync(ControlMessage.CreatePeerLeft(peer.PeerId), excludePeerId: peer.PeerId).ConfigureAwait(false);

            tcp.Dispose();
        }
    }

    private async Task UdpReceiveLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _udpClient != null)
        {
            UdpReceiveResult result;
            try
            {
                result = await _udpClient.ReceiveAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { continue; }

            if (!VoicePacketCodec.TryParse(result.Buffer, out var packet))
                continue;

            if (!_peers.TryGetValue(packet.PeerId, out var sender) || sender.IsHost || sender.SessionToken != packet.SessionToken)
                continue;

            sender.UdpEndPoint = result.RemoteEndPoint;
            sender.LastSeenUtc = DateTime.UtcNow;

            if (packet.IsKeepalive)
                continue;

            ForwardVoiceToOthers(sender.PeerId, result.Buffer, packet);
        }
    }

    private void ForwardVoiceToOthers(ushort senderPeerId, byte[] rawDatagram, VoicePacket parsedPacket)
    {
        foreach (var kvp in _peers)
        {
            if (kvp.Key == senderPeerId)
                continue;

            var target = kvp.Value;
            if (target.IsHost)
            {
                target.LocalVoiceSink?.Invoke(parsedPacket);
            }
            else if (target.UdpEndPoint is IPEndPoint ep && _udpClient != null)
            {
                try
                {
                    _ = _udpClient.SendAsync(rawDatagram, rawDatagram.Length, ep);
                }
                catch (ObjectDisposedException) { }
                catch (SocketException) { }
            }
        }
    }

    private async Task WatchdogLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(1000, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }

            var cutoff = DateTime.UtcNow.AddSeconds(-6);
            foreach (var kvp in _peers)
            {
                if (kvp.Value.IsHost)
                    continue;

                if (kvp.Value.LastSeenUtc < cutoff)
                {
                    if (_peers.TryRemove(kvp.Key, out var stale))
                    {
                        stale.Tcp?.Dispose();
                        await BroadcastControlAsync(ControlMessage.CreatePeerLeft(stale.PeerId), excludePeerId: stale.PeerId).ConfigureAwait(false);
                    }
                }
            }
        }
    }

    private async Task BroadcastControlAsync(ControlMessage message, ushort excludePeerId)
    {
        foreach (var kvp in _peers)
        {
            if (kvp.Key == excludePeerId)
                continue;

            await SendToPeerAsync(kvp.Value, message, _cts?.Token ?? CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static async Task SendToPeerAsync(ConnectedPeer peer, ControlMessage message, CancellationToken ct)
    {
        if (peer.IsHost)
        {
            peer.LocalControlSink?.Invoke(message);
            return;
        }

        if (peer.Stream == null)
            return;

        try
        {
            await peer.WriteLock.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            await ControlFraming.WriteAsync(peer.Stream, message, ct).ConfigureAwait(false);
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        catch (OperationCanceledException) { }
        finally
        {
            peer.WriteLock.Release();
        }
    }

    private static async Task TrySendRejected(NetworkStream stream, string reason, CancellationToken ct)
    {
        try
        {
            await ControlFraming.WriteAsync(stream, ControlMessage.CreateJoinRejected(reason), ct).ConfigureAwait(false);
        }
        catch { /* Ignore */ }
    }

    private static void DisableUdpConnReset(Socket socket)
    {
        if (!OperatingSystem.IsWindows()) return;
        const int SioUdpConnReset = -1744830452; // IOC_IN | IOC_VENDOR | 12
        try { socket.IOControl((IOControlCode)SioUdpConnReset, [0, 0, 0, 0], null); }
        catch { /* Ignore on non-supporting sockets */ }
    }

    private static uint GenerateToken()
    {
        Span<byte> bytes = stackalloc byte[4];
        RandomNumberGenerator.Fill(bytes);
        uint value = BitConverter.ToUInt32(bytes);
        return value == 0 ? 1u : value;
    }

    public async Task StopAsync()
    {
        if (_cts == null)
            return;

        _cts.Cancel();
        _tcpListener?.Stop();
        _udpClient?.Dispose();

        foreach (var peer in _peers.Values)
            peer.Tcp?.Dispose();

        _peers.Clear();

        var tasks = new[] { _tcpAcceptLoop, _udpReceiveLoop, _watchdogLoop }
            .OfType<Task>()
            .ToArray();

        try { await Task.WhenAll(tasks).ConfigureAwait(false); }
        catch { /* Expected on shutdown */ }

        _cts.Dispose();
        _cts = null;
        _tcpListener = null;
        _udpClient = null;
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}
