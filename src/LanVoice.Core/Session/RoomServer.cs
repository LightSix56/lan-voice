using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using LanVoice.Core.Audio;
using LanVoice.Core.Protocol;

namespace LanVoice.Core.Session;

public sealed partial class RoomServer : ILocalServerBridge, IAsyncDisposable
{
    public const int MaxPeers = 16;
    public const int MaxNicknameLength = 32;
    public const int MaxChatTextLength = ChatStore.MaxTextLength;
    public const int ChatHistorySize = 100;
    private const int MaxPendingHandshakes = 16;
    private static readonly TimeSpan ControlWriteTimeout = TimeSpan.FromSeconds(2);

    private sealed class ConnectedPeer
    {
        public required ushort PeerId { get; init; }
        public required uint SessionToken { get; init; }
        public required string Nickname { get; set; }
        public required bool IsHost { get; init; }
        public bool IsMuted { get; set; }
        public volatile bool IsStreaming;
        public volatile int StreamViewers;
        public DateTime LastTypingUtc { get; set; } = DateTime.MinValue;
        public TcpClient? Tcp { get; init; }
        public NetworkStream? Stream { get; init; }
        public SemaphoreSlim WriteLock { get; } = new(1, 1);
        public IPEndPoint? UdpEndPoint { get; set; }
        public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;
        public Action<ControlMessage>? LocalControlSink { get; init; }
        public Action<VoicePacket>? LocalVoiceSink { get; init; }
        public ConcurrentDictionary<TcpClient, byte> DataConnections { get; } = new();

        public PeerInfo ToPeerInfo() => new(PeerId, Nickname, IsHost, IsMuted, IsStreaming, IsStreaming ? StreamViewers : 0);
    }

    private readonly IPAddress _bindAddress;
    private readonly int _requestedPort;
    private readonly ConcurrentDictionary<ushort, ConnectedPeer> _peers = new();
    private readonly object _idLock = new();
    private ushort _nextPeerId = 2;
    private int _pendingHandshakes;

    private readonly ChatStore _chat = new(ChatHistorySize);

    private TcpListener? _tcpListener;
    private UdpClient? _udpClient;
    private CancellationTokenSource? _cts;
    private Task? _tcpAcceptLoop;
    private Task? _udpReceiveLoop;
    private Task? _watchdogLoop;

    public RoomServer(IPAddress bindAddress, int port = AudioConstants.DefaultPort, string? storageDirectory = null)
    {
        _bindAddress = bindAddress;
        _requestedPort = port;
        _storageDirectory = storageDirectory ?? Path.Combine(Path.GetTempPath(), "LanVoice", "room-" + Guid.NewGuid().ToString("N"));
    }

    public IPAddress BindAddress => _bindAddress;

    /// <summary>Unique per server instance: lets clients tell a restarted room from a short network drop.</summary>
    public string RoomId { get; } = Guid.NewGuid().ToString("N");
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
            Nickname = NormalizeNickname(nickname, "Хост"),
            IsHost = true,
            LocalControlSink = onControlMessage,
            LocalVoiceSink = onVoicePacket
        };

        _peers[1] = hostPeer;
        var list = _peers.Values.Select(p => p.ToPeerInfo()).ToList();
        foreach (var chat in SnapshotChatHistory())
            onControlMessage(ControlMessage.CreateChatMessage(chat));
        return new LocalJoinResult(1, sessionToken, list, RoomId);
    }

    public void SendLocalControl(ControlMessage message)
    {
        if (!_peers.TryGetValue(1, out var hostPeer))
            return;

        if (IsChatCommand(message.Type))
        {
            _ = HandleChatCommandAsync(hostPeer, message);
            return;
        }

        switch (message.Type)
        {
            case ControlMessageType.MuteState when message.IsMuted.HasValue:
                hostPeer.IsMuted = message.IsMuted.Value;
                _ = BroadcastControlAsync(ControlMessage.CreatePeerMuteChanged(1, hostPeer.IsMuted), excludePeerId: 1);
                break;

            case ControlMessageType.Leave:
                LeaveLocal();
                break;
        }
    }

    public void SendLocalVoice(VoicePacket packet)
    {
        if (packet.IsKeepalive)
            return;

        // Session tokens are never forwarded: other peers must not learn them.
        byte[] raw = new byte[AudioConstants.VoiceHeaderBytes + packet.OpusPayload.Length];
        VoicePacketCodec.Write(raw, 1, 0, packet.Sequence, packet.TimestampSamples, packet.OpusPayload.Span);
        ForwardVoiceToOthers(senderPeerId: 1, raw, packet with { SessionToken = 0 });
    }

    public void LeaveLocal() => _ = RemovePeerAsync(1);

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

            if (Interlocked.Increment(ref _pendingHandshakes) > MaxPendingHandshakes)
            {
                Interlocked.Decrement(ref _pendingHandshakes);
                client.Dispose();
                continue;
            }

            client.NoDelay = true;
            _ = Task.Run(() => HandleTcpClientAsync(client, ct), CancellationToken.None);
        }
    }

    private async Task HandleTcpClientAsync(TcpClient tcp, CancellationToken ct)
    {
        ConnectedPeer? peer = null;
        bool handshakePending = true;
        try
        {
            await using var stream = tcp.GetStream();
            ControlMessage? first;
            using (var joinTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                joinTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                first = await ControlFraming.ReadAsync(stream, joinTimeout.Token).ConfigureAwait(false);
            }

            Interlocked.Decrement(ref _pendingHandshakes);
            handshakePending = false;

            if (first == null || (first.Type != ControlMessageType.JoinRequest && first.Type != ControlMessageType.DataHello))
            {
                await TrySendRejected(stream, "Ожидался запрос входа (JoinRequest).", ct);
                return;
            }

            if (first.ProtocolVersion != AudioConstants.ProtocolVersion)
            {
                string reason = $"Несовместимая версия LanVoice (протокол {first.ProtocolVersion}, у хоста {AudioConstants.ProtocolVersion}). Обновите программу.";
                if (first.Type == ControlMessageType.DataHello)
                    await TrySendDataRejected(stream, reason, ct);
                else
                    await TrySendRejected(stream, reason, ct);
                return;
            }

            if (first.Type == ControlMessageType.DataHello)
            {
                await HandleDataConnectionAsync(first, tcp, stream, ct).ConfigureAwait(false);
                return;
            }

            // The peer is registered with its write lock already held, so no broadcast
            // (PeerJoined / PeerMuteChanged / PeerLeft / ChatMessage) can reach it before JoinAccepted.
            lock (_idLock)
            {
                if (_peers.Count < MaxPeers)
                {
                    ushort newId = AllocatePeerIdLocked();
                    peer = new ConnectedPeer
                    {
                        PeerId = newId,
                        SessionToken = GenerateToken(),
                        Nickname = NormalizeNickname(first.Nickname, $"Участник {newId}"),
                        IsHost = false,
                        Tcp = tcp,
                        Stream = stream
                    };
                    peer.WriteLock.Wait();
                    _peers[newId] = peer;
                }
            }

            if (peer == null)
            {
                await TrySendRejected(stream, $"Комната заполнена (максимум {MaxPeers} участников).", ct);
                return;
            }

            try
            {
                var allPeers = _peers.Values.OrderBy(p => p.PeerId).Select(p => p.ToPeerInfo()).ToList();
                using var writeTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                writeTimeout.CancelAfter(TimeSpan.FromSeconds(10));
                await ControlFraming.WriteAsync(
                    stream,
                    ControlMessage.CreateJoinAccepted(peer.PeerId, peer.SessionToken, allPeers, RoomId),
                    writeTimeout.Token).ConfigureAwait(false);

                // Chat history; a message posted concurrently may arrive twice — clients dedupe by MessageId.
                foreach (var chat in SnapshotChatHistory())
                    await ControlFraming.WriteAsync(stream, ControlMessage.CreateChatMessage(chat), writeTimeout.Token).ConfigureAwait(false);
            }
            finally
            {
                peer.WriteLock.Release();
            }

            await BroadcastControlAsync(ControlMessage.CreatePeerJoined(peer.ToPeerInfo()), excludePeerId: peer.PeerId).ConfigureAwait(false);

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

                    case var t when IsChatCommand(t):
                        await HandleChatCommandAsync(peer, msg).ConfigureAwait(false);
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
        catch (ObjectDisposedException) { }
        finally
        {
            if (handshakePending)
                Interlocked.Decrement(ref _pendingHandshakes);

            if (peer != null)
                await RemovePeerAsync(peer.PeerId).ConfigureAwait(false);

            tcp.Dispose();
        }
    }

    private async Task RemovePeerAsync(ushort peerId)
    {
        if (!_peers.TryRemove(peerId, out var removed))
            return;

        removed.Tcp?.Dispose();
        foreach (var data in removed.DataConnections.Keys)
            data.Dispose();
        EndStreamRelay(peerId);

        await BroadcastControlAsync(ControlMessage.CreatePeerLeft(peerId), excludePeerId: peerId).ConfigureAwait(false);
    }

    private IReadOnlyList<ChatMessageInfo> SnapshotChatHistory() => _chat.Snapshot();

    private static bool IsChatCommand(ControlMessageType type) => type is
        ControlMessageType.ChatSend or ControlMessageType.ChatEdit or ControlMessageType.ChatDelete or
        ControlMessageType.ChatReact or ControlMessageType.Typing;

    private async Task<ChatMessageInfo?> PostChatAsync(ConnectedPeer from, string? text, ChatAttachment? attachment, long? replyToId = null)
    {
        var chat = _chat.Post(from.PeerId, from.Nickname, text, attachment, replyToId);
        if (chat == null)
            return null;

        // Everyone, the author included, gets the message from the server: one ordering for all.
        await BroadcastControlAsync(ControlMessage.CreateChatMessage(chat), excludePeerId: 0).ConfigureAwait(false);
        return chat;
    }

    private async Task HandleChatCommandAsync(ConnectedPeer peer, ControlMessage msg)
    {
        ChatMessageInfo? updated = null;
        switch (msg.Type)
        {
            case ControlMessageType.ChatSend:
                await PostChatAsync(peer, msg.Text, attachment: null, msg.ReplyToId).ConfigureAwait(false);
                return;

            case ControlMessageType.ChatEdit when msg.MessageId is long editId:
                updated = _chat.Edit(peer.PeerId, editId, msg.Text);
                break;

            case ControlMessageType.ChatDelete when msg.MessageId is long deleteId:
                updated = _chat.Delete(peer.PeerId, peer.IsHost, deleteId);
                break;

            case ControlMessageType.ChatReact when msg.MessageId is long reactId:
                updated = _chat.ToggleReaction(peer.PeerId, reactId, msg.Emoji);
                break;

            case ControlMessageType.Typing:
                // At most one typing notice per second per peer reaches the others.
                var now = DateTime.UtcNow;
                if (now - peer.LastTypingUtc < TimeSpan.FromSeconds(1))
                    return;
                peer.LastTypingUtc = now;
                await BroadcastControlAsync(ControlMessage.CreatePeerTyping(peer.PeerId), excludePeerId: peer.PeerId).ConfigureAwait(false);
                return;
        }

        if (updated != null)
            await BroadcastControlAsync(ControlMessage.CreateChatUpdated(updated), excludePeerId: 0).ConfigureAwait(false);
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

            // Strip the sender's session token before forwarding: otherwise any participant
            // could reuse it to impersonate the sender and redirect its UDP route.
            BinaryPrimitives.WriteUInt32LittleEndian(result.Buffer.AsSpan(4), 0);
            ForwardVoiceToOthers(sender.PeerId, result.Buffer, packet with { SessionToken = 0 });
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
                try { target.LocalVoiceSink?.Invoke(parsedPacket); }
                catch { /* A failing local sink must not stop the UDP receive loop */ }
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
                if (!kvp.Value.IsHost && kvp.Value.LastSeenUtc < cutoff)
                    await RemovePeerAsync(kvp.Key).ConfigureAwait(false);
            }
        }
    }

    private Task BroadcastControlAsync(ControlMessage message, ushort excludePeerId)
    {
        CancellationToken ct;
        try { ct = _cts?.Token ?? CancellationToken.None; }
        catch (ObjectDisposedException) { return Task.CompletedTask; }

        var sends = _peers
            .Where(kvp => kvp.Key != excludePeerId)
            .Select(kvp => SendToPeerAsync(kvp.Value, message, ct))
            .ToArray();
        return Task.WhenAll(sends);
    }

    private static async Task SendToPeerAsync(ConnectedPeer peer, ControlMessage message, CancellationToken ct)
    {
        if (peer.IsHost)
        {
            try { peer.LocalControlSink?.Invoke(message); }
            catch { /* A failing local sink must not break the server loops */ }
            return;
        }

        if (peer.Stream == null)
            return;

        // A peer that does not drain its socket must not stall everyone else:
        // on timeout its connection is dropped (a partially written frame is unrecoverable anyway).
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ControlWriteTimeout);

        try
        {
            await peer.WriteLock.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!ct.IsCancellationRequested)
                peer.Tcp?.Dispose();
            return;
        }

        try
        {
            await ControlFraming.WriteAsync(peer.Stream, message, timeout.Token).ConfigureAwait(false);
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        catch (OperationCanceledException)
        {
            if (!ct.IsCancellationRequested)
                peer.Tcp?.Dispose();
        }
        finally
        {
            peer.WriteLock.Release();
        }
    }

    private ushort AllocatePeerIdLocked()
    {
        // Ids 0 (invalid) and 1 (host) are reserved; ids still in use are skipped after wrap-around.
        while (true)
        {
            ushort id = _nextPeerId;
            _nextPeerId = _nextPeerId == ushort.MaxValue ? (ushort)2 : (ushort)(_nextPeerId + 1);
            if (id >= 2 && !_peers.ContainsKey(id))
                return id;
        }
    }

    public static string NormalizeNickname(string? nickname, string fallback)
    {
        if (string.IsNullOrWhiteSpace(nickname))
            return fallback;

        string cleaned = new string(nickname.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (cleaned.Length == 0)
            return fallback;

        return cleaned.Length <= MaxNicknameLength ? cleaned : cleaned[..MaxNicknameLength].TrimEnd();
    }

    private static async Task TrySendRejected(NetworkStream stream, string reason, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ControlWriteTimeout);
            await ControlFraming.WriteAsync(stream, ControlMessage.CreateJoinRejected(reason), timeout.Token).ConfigureAwait(false);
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
        {
            peer.Tcp?.Dispose();
            foreach (var data in peer.DataConnections.Keys)
                data.Dispose();
        }

        _peers.Clear();
        foreach (var publisherId in _streams.Keys)
            EndStreamRelay(publisherId);

        var tasks = new[] { _tcpAcceptLoop, _udpReceiveLoop, _watchdogLoop }
            .OfType<Task>()
            .ToArray();

        try { await Task.WhenAll(tasks).ConfigureAwait(false); }
        catch { /* Expected on shutdown */ }

        _cts.Dispose();
        _cts = null;
        _tcpListener = null;
        _udpClient = null;

        DeleteStorage();
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}
