using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Channels;
using LanVoice.Core.Audio;
using LanVoice.Core.Protocol;
using LanVoice.Core.Updates;

namespace LanVoice.Core.Session;

public sealed partial class RoomServer : ILocalServerBridge, IAsyncDisposable
{
    public const int MaxPeers = 16;
    public const int MaxNicknameLength = 32;
    public const int MaxAvatarBase64Length = 32_768;
    public const int MaxChatTextLength = ChatStore.MaxTextLength;
    public const int ChatHistorySize = 100;
    private const int MaxPendingHandshakes = 16;
    private const int ControlQueueCapacity = 512;
    private const long PeerWatchdogTimeoutMs = 18_000;
    private static readonly TimeSpan ControlWriteTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan JoinHandshakeTimeout = TimeSpan.FromSeconds(10);

    private sealed class ConnectedPeer
    {
        public required ushort PeerId { get; init; }
        public required uint SessionToken { get; init; }
        public required string Nickname { get; set; }
        public required bool IsHost { get; init; }
        public bool IsMuted { get; set; }
        public string? AvatarBase64 { get; set; }
        public string? EndpointIp { get; init; }
        public volatile int ChannelId = 1;
        public volatile bool IsStreaming;
        public volatile int StreamViewers;
        public DateTime LastTypingUtc { get; set; } = DateTime.MinValue;
        private long _lastSoundboardMs = -10_000;
        public bool TryAcquireSoundboardSlot(long minIntervalMs = 750)
        {
            long now = Environment.TickCount64;
            long prev = Volatile.Read(ref _lastSoundboardMs);
            if (now - prev < minIntervalMs)
                return false;
            return Interlocked.CompareExchange(ref _lastSoundboardMs, now, prev) == prev;
        }
        private long _annotationWindowStartMs;
        private int _annotationWindowCount;
        private readonly object _annotationRateLock = new();
        public bool TryAcquireAnnotationSlot(int maxPerSecond = 45)
        {
            long now = Environment.TickCount64;
            lock (_annotationRateLock)
            {
                if (now - _annotationWindowStartMs >= 1000)
                {
                    _annotationWindowStartMs = now;
                    _annotationWindowCount = 1;
                    return true;
                }
                if (_annotationWindowCount >= maxPerSecond)
                    return false;
                _annotationWindowCount++;
                return true;
            }
        }
        public TcpClient? Tcp { get; init; }
        public Stream? Stream { get; init; }
        public Channel<ControlMessage>? Outbound { get; init; }
        public Task? WriterTask { get; set; }
        public IPEndPoint? UdpEndPoint { get; set; }
        private long _lastSeenMs = Environment.TickCount64;
        public long LastSeenMs => Volatile.Read(ref _lastSeenMs);
        public void Touch() => Volatile.Write(ref _lastSeenMs, Environment.TickCount64);
        public Action<ControlMessage>? LocalControlSink { get; init; }
        public Action<VoicePacket>? LocalVoiceSink { get; init; }
        public ConcurrentDictionary<TcpClient, byte> DataConnections { get; } = new();
        public AesGcm? VoiceGcm { get; init; }
        public VoiceReplayWindow ReplayWindow { get; } = new();
        public object VoiceCipherLock { get; } = new();
        private bool _voiceDisposed;
        private uint _s2cVoiceNonce;

        public uint NextS2CNonce() => Interlocked.Increment(ref _s2cVoiceNonce);

        public bool TryDecryptVoice(ReadOnlySpan<byte> datagram, out VoicePacket packet)
        {
            packet = default;
            lock (VoiceCipherLock)
            {
                if (_voiceDisposed || VoiceGcm == null)
                    return false;
                return VoicePacketCodec.TryDecrypt(datagram, VoiceGcm, isServerToClient: false, ReplayWindow, out packet);
            }
        }

        public byte[]? TryEncryptVoice(VoicePacket parsedPacket)
        {
            lock (VoiceCipherLock)
            {
                if (_voiceDisposed || VoiceGcm == null)
                    return null;
                byte[] datagram = new byte[AudioConstants.EncryptedVoiceOverheadBytes + parsedPacket.OpusPayload.Length];
                VoicePacketCodec.WriteEncrypted(
                    datagram, VoiceGcm, isServerToClient: true,
                    parsedPacket.PeerId, SessionToken,
                    parsedPacket.Sequence, parsedPacket.TimestampSamples,
                    NextS2CNonce(), parsedPacket.OpusPayload.Span);
                return datagram;
            }
        }

        public void DisposeVoiceCipher()
        {
            lock (VoiceCipherLock)
            {
                if (_voiceDisposed)
                    return;
                _voiceDisposed = true;
                VoiceGcm?.Dispose();
            }
        }

        public PeerInfo ToPeerInfo() => new(PeerId, Nickname, IsHost, IsMuted, IsStreaming, IsStreaming ? StreamViewers : 0, AvatarBase64, EndpointIp, ChannelId);
    }

    private readonly IPAddress _bindAddress;
    private readonly int _requestedPort;
    private readonly string _password;
    private readonly byte[] _roomSalt;
    private readonly byte[] _roomPsk;
    private readonly AuthRateLimiter _rateLimiter = new();
    private readonly ConcurrentDictionary<ushort, ConnectedPeer> _peers = new();
    private readonly object _idLock = new();
    private readonly List<VoiceChannelInfo> _channels = [new VoiceChannelInfo(1, "Основной", IsDefault: true)];
    private int _nextChannelId = 2;
    public const int MaxChannels = 16;
    private ushort _nextPeerId = 2;
    private int _pendingHandshakes;

    private readonly ChatStore _chat;

    private TcpListener? _tcpListener;
    private UdpClient? _udpClient;
    private CancellationTokenSource? _cts;
    private Task? _tcpAcceptLoop;
    private Task? _udpReceiveLoop;
    private Task? _watchdogLoop;

    public RoomServer(IPAddress bindAddress, int port = AudioConstants.DefaultPort, string? storageDirectory = null, string? password = null)
    {
        _bindAddress = bindAddress;
        _requestedPort = port;
        _password = password ?? string.Empty;
        _roomSalt = SecureTransport.GenerateSalt();
        _roomPsk = SecureTransport.DeriveRoomPsk(_password, _roomSalt);
        _storageDirectory = storageDirectory ?? Path.Combine(Path.GetTempPath(), "LanVoice", "room-" + Guid.NewGuid().ToString("N"));
        _chat = new ChatStore(ChatHistorySize, att => ReleaseStoredFile(att.FileId));
    }

    public IPAddress BindAddress => _bindAddress;
    public bool HasPassword => !string.IsNullOrEmpty(_password);
    public string Password => _password;

    /// <summary>Unique per server instance: lets clients tell a restarted room from a short network drop.</summary>
    public string RoomId { get; } = Guid.NewGuid().ToString("N");
    public int BoundPort { get; private set; }

    /// <summary>Optional provider returning the latest LanVoice.exe available on this host PC for peers to download.</summary>
    public Func<LocalReleaseInfo?>? ReleaseProvider { get; set; }

    /// <summary>Raised when any peer (including host) sends a music player command (peerId, nickname, action, target).</summary>
    public event Action<ushort, string, string, string?>? MusicCommandReceived;

    /// <summary>Raised when a remote peer uploads an audio file to the music queue (peerId, nickname, fileName, savedPath).</summary>
    public event Action<ushort, string, string, string>? MusicFileUploaded;

    private volatile MusicStateInfo? _lastMusicState;

    public Task BroadcastMusicStateAsync(MusicStateInfo state)
    {
        _lastMusicState = state;
        return BroadcastControlAsync(ControlMessage.CreateMusicState(state), excludePeerId: 0);
    }

    public Task StartAsync(CancellationToken ct = default)
    {
        if (_cts != null)
            throw new InvalidOperationException("Server already started.");

        ct.ThrowIfCancellationRequested();

        if (_requestedPort == 0)
        {
            StartOnAnyFreePort();
        }
        else
        {
            _tcpListener = new TcpListener(_bindAddress, _requestedPort);
            _tcpListener.Start();
            BoundPort = ((IPEndPoint)_tcpListener.LocalEndpoint).Port;

            try
            {
                _udpClient = new UdpClient(new IPEndPoint(_bindAddress, BoundPort));
            }
            catch
            {
                _tcpListener.Stop();
                _tcpListener = null;
                throw;
            }
        }

        DisableUdpConnReset(_udpClient!.Client);
        try
        {
            _udpClient.Client.ReceiveBufferSize = 256 * 1024;
            _udpClient.Client.SendBufferSize = 256 * 1024;
        }
        catch { }

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _tcpAcceptLoop = Task.Run(() => AcceptLoopAsync(token), token);
        _udpReceiveLoop = Task.Run(() => UdpReceiveLoopAsync(token), token);
        _watchdogLoop = Task.Run(() => WatchdogLoopAsync(token), token);
        return Task.CompletedTask;
    }

    private void StartOnAnyFreePort()
    {
        var tcp = new TcpListener(_bindAddress, 0);
        tcp.Start();
        int port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        try
        {
            _udpClient = new UdpClient(new IPEndPoint(_bindAddress, port));
            _tcpListener = tcp;
            BoundPort = port;
            return;
        }
        catch (SocketException)
        {
            tcp.Stop();
        }

        // Fallback outside the OS dynamic range if ephemeral UDP ports are exhausted/excluded.
        int start = 30000 + Random.Shared.Next(0, 10000);
        for (int i = 0; i < 200; i++)
        {
            int candidate = 30000 + ((start - 30000 + i) % 18000);
            TcpListener? candidateTcp = null;
            try
            {
                candidateTcp = new TcpListener(_bindAddress, candidate);
                candidateTcp.Start();
                _udpClient = new UdpClient(new IPEndPoint(_bindAddress, candidate));
                _tcpListener = candidateTcp;
                BoundPort = candidate;
                return;
            }
            catch (SocketException)
            {
                try { candidateTcp?.Stop(); } catch { }
            }
        }

        throw new SocketException((int)SocketError.NoBufferSpaceAvailable);
    }

    public LocalJoinResult JoinLocal(string nickname, Action<ControlMessage> onControlMessage, Action<VoicePacket> onVoicePacket)
    {
        uint sessionToken = GenerateToken();
        ConnectedPeer hostPeer;
        List<VoiceChannelInfo> channels;
        lock (_idLock)
        {
            string uniqueNick = AllocateUniqueNicknameLocked(nickname, "Хост", excludePeerId: 1);
            hostPeer = new ConnectedPeer
            {
                PeerId = 1,
                SessionToken = sessionToken,
                Nickname = uniqueNick,
                IsHost = true,
                EndpointIp = _bindAddress.ToString(),
                LocalControlSink = onControlMessage,
                LocalVoiceSink = onVoicePacket
            };
            _peers[1] = hostPeer;
            channels = _channels.ToList();
        }

        var list = _peers.Values.Select(p => p.ToPeerInfo()).ToList();
        return new LocalJoinResult(1, sessionToken, list, RoomId, SnapshotChatHistory().ToList(), channels);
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
        if (IsChannelCommand(message.Type))
        {
            _ = HandleChannelCommandAsync(hostPeer, message);
            return;
        }

        switch (message.Type)
        {
            case ControlMessageType.MuteState when message.IsMuted.HasValue:
                hostPeer.IsMuted = message.IsMuted.Value;
                _ = BroadcastControlAsync(ControlMessage.CreatePeerMuteChanged(1, hostPeer.IsMuted), excludePeerId: 1);
                break;

            case ControlMessageType.AvatarUpdate:
                hostPeer.AvatarBase64 = NormalizeAvatar(message.AvatarBase64);
                _ = BroadcastControlAsync(ControlMessage.CreatePeerAvatarChanged(1, hostPeer.AvatarBase64), excludePeerId: 1);
                break;

            case ControlMessageType.SoundboardPlay when message.Soundboard is { } clip:
                _ = HandleSoundboardAsync(hostPeer, clip);
                break;

            case ControlMessageType.MusicCommand when !string.IsNullOrWhiteSpace(message.MusicAction):
                MusicCommandReceived?.Invoke(1, hostPeer.Nickname, message.MusicAction!, message.MusicTarget);
                break;

            case ControlMessageType.StreamAnnotation when message.StreamAnnotation is { } ann:
                _ = HandleStreamAnnotationAsync(hostPeer, ann);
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

        // Each remote peer receives an individually AES-256-GCM encrypted packet under its own VoiceKey.
        ForwardVoiceToOthers(senderPeerId: 1, packet with { SessionToken = 0 });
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
            ConfigureTcpKeepAlive(client);
            _ = Task.Run(() => HandleTcpClientAsync(client, ct), CancellationToken.None);
        }
    }

    private async Task HandleTcpClientAsync(TcpClient tcp, CancellationToken ct)
    {
        ConnectedPeer? peer = null;
        bool handshakePending = true;
        try
        {
            await using var rawStream = tcp.GetStream();
            var remoteIp = (tcp.Client.RemoteEndPoint as IPEndPoint)?.Address;
            EncryptedRecordStream? encryptedStream;
            ControlMessage? first;
            using (var joinTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                joinTimeout.CancelAfter(JoinHandshakeTimeout);
                encryptedStream = await SecureTransport.HandshakeServerAsync(
                    rawStream, _roomSalt, _roomPsk, remoteIp, _rateLimiter, joinTimeout.Token).ConfigureAwait(false);
                if (encryptedStream == null)
                    return;

                first = await ControlFraming.ReadAsync(encryptedStream, joinTimeout.Token).ConfigureAwait(false);
            }

            await using var stream = encryptedStream;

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

            // Register the peer with JoinAccepted + history queued into its outbound channel first,
            // so no broadcast can overtake JoinAccepted and slow handshakes never stall other peers.
            lock (_idLock)
            {
                if (_peers.Count < MaxPeers)
                {
                    ushort newId = AllocatePeerIdLocked();
                    var outbound = Channel.CreateBounded<ControlMessage>(new BoundedChannelOptions(ControlQueueCapacity)
                    {
                        FullMode = BoundedChannelFullMode.Wait,
                        SingleReader = true
                    });
                    byte[] voiceKey = SecureTransport.GenerateVoiceKey();
                    var voiceGcm = new AesGcm(voiceKey, AudioConstants.EncryptedVoiceTagBytes);
                    string voiceKeyBase64 = Convert.ToBase64String(voiceKey);
                    CryptographicOperations.ZeroMemory(voiceKey);

                    peer = new ConnectedPeer
                    {
                        PeerId = newId,
                        SessionToken = GenerateToken(),
                        Nickname = AllocateUniqueNicknameLocked(first.Nickname, $"Участник {newId}", excludePeerId: newId),
                        IsHost = false,
                        AvatarBase64 = NormalizeAvatar(first.AvatarBase64),
                        EndpointIp = remoteIp?.ToString(),
                        Tcp = tcp,
                        Stream = stream,
                        Outbound = outbound,
                        VoiceGcm = voiceGcm
                    };
                    var allPeers = _peers.Values
                        .Append(peer)
                        .OrderBy(p => p.PeerId)
                        .Select(p => p.ToPeerInfo())
                        .ToList();
                    var localRelease = ReleaseProvider?.Invoke();
                    string? releaseSha256 = localRelease == null
                        ? null
                        : (localRelease.Sha256 ?? ReleaseScanner.ComputeFileSha256Hex(localRelease.FilePath));
                    var channelsSnapshot = _channels.ToList();
                    outbound.Writer.TryWrite(ControlMessage.CreateJoinAccepted(
                        peer.PeerId, peer.SessionToken, allPeers, RoomId, voiceKeyBase64,
                        appVersion: localRelease?.Version, appUpdateSize: localRelease?.FileSize,
                        channels: channelsSnapshot, appUpdateSha256: releaseSha256));
                    foreach (var chat in SnapshotChatHistory())
                        outbound.Writer.TryWrite(ControlMessage.CreateChatMessage(chat));
                    if (_lastMusicState is { } musicState)
                        outbound.Writer.TryWrite(ControlMessage.CreateMusicState(musicState));

                    _peers[newId] = peer;
                    peer.WriterTask = Task.Run(() => PeerWriteLoopAsync(peer, ct), ct);
                }
            }

            if (peer == null)
            {
                await TrySendRejected(stream, $"Комната заполнена (максимум {MaxPeers} участников).", ct);
                return;
            }

            await BroadcastControlAsync(ControlMessage.CreatePeerJoined(peer.ToPeerInfo()), excludePeerId: peer.PeerId).ConfigureAwait(false);

            while (!ct.IsCancellationRequested)
            {
                var msg = await ControlFraming.ReadAsync(stream, ct).ConfigureAwait(false);
                if (msg == null)
                    break;

                peer.Touch();

                switch (msg.Type)
                {
                    case ControlMessageType.Ping:
                        await SendToPeerAsync(peer, ControlMessage.CreatePong(msg.ClientTicksMs ?? 0), ct).ConfigureAwait(false);
                        break;

                    case ControlMessageType.MuteState when msg.IsMuted.HasValue:
                        peer.IsMuted = msg.IsMuted.Value;
                        await BroadcastControlAsync(ControlMessage.CreatePeerMuteChanged(peer.PeerId, peer.IsMuted), excludePeerId: peer.PeerId).ConfigureAwait(false);
                        break;

                    case ControlMessageType.AvatarUpdate:
                        peer.AvatarBase64 = NormalizeAvatar(msg.AvatarBase64);
                        await BroadcastControlAsync(ControlMessage.CreatePeerAvatarChanged(peer.PeerId, peer.AvatarBase64), excludePeerId: peer.PeerId).ConfigureAwait(false);
                        break;

                    case var t when IsChatCommand(t):
                        await HandleChatCommandAsync(peer, msg).ConfigureAwait(false);
                        break;

                    case var t when IsChannelCommand(t):
                        await HandleChannelCommandAsync(peer, msg).ConfigureAwait(false);
                        break;

                    case ControlMessageType.SoundboardPlay when msg.Soundboard is { } clip:
                        await HandleSoundboardAsync(peer, clip).ConfigureAwait(false);
                        break;

                    case ControlMessageType.MusicCommand when !string.IsNullOrWhiteSpace(msg.MusicAction):
                        MusicCommandReceived?.Invoke(peer.PeerId, peer.Nickname, msg.MusicAction!, msg.MusicTarget);
                        break;

                    case ControlMessageType.StreamAnnotation when msg.StreamAnnotation is { } ann:
                        await HandleStreamAnnotationAsync(peer, ann).ConfigureAwait(false);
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
            {
                await RemovePeerAsync(peer.PeerId).ConfigureAwait(false);
                if (peer.WriterTask != null)
                {
                    try { await peer.WriterTask.ConfigureAwait(false); }
                    catch { }
                }
            }

            tcp.Dispose();
        }
    }

    private async Task RemovePeerAsync(ushort peerId)
    {
        if (!_peers.TryRemove(peerId, out var removed))
            return;

        removed.Outbound?.Writer.TryComplete();
        removed.DisposeVoiceCipher();
        removed.Tcp?.Dispose();
        foreach (var data in removed.DataConnections.Keys)
            data.Dispose();
        EndStreamRelay(peerId);

        await BroadcastControlAsync(ControlMessage.CreatePeerLeft(peerId), excludePeerId: peerId).ConfigureAwait(false);
    }

    private IReadOnlyList<ChatMessageInfo> SnapshotChatHistory() => _chat.Snapshot();

    private static bool IsChatCommand(ControlMessageType type) => type is
        ControlMessageType.ChatSend or ControlMessageType.ChatEdit or ControlMessageType.ChatDelete or
        ControlMessageType.ChatReact or ControlMessageType.ChatPin or ControlMessageType.Typing;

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

            case ControlMessageType.ChatPin when msg.MessageId is long pinId:
                updated = _chat.TogglePin(peer.PeerId, peer.IsHost, pinId);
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

    private static bool IsChannelCommand(ControlMessageType type) => type is
        ControlMessageType.ChannelCreate or ControlMessageType.ChannelRename or
        ControlMessageType.ChannelDelete or ControlMessageType.ChannelJoin or
        ControlMessageType.ChannelMovePeer;

    private async Task HandleChannelCommandAsync(ConnectedPeer peer, ControlMessage msg)
    {
        List<VoiceChannelInfo>? channelsSnapshot = null;
        List<PeerInfo>? peersSnapshot = null;

        lock (_idLock)
        {
            switch (msg.Type)
            {
                case ControlMessageType.ChannelCreate:
                {
                    if (_channels.Count >= MaxChannels)
                        return;
                    int newId = _nextChannelId++;
                    string name = NormalizeChannelName(msg.ChannelName, $"Канал {newId}");
                    _channels.Add(new VoiceChannelInfo(newId, name, IsDefault: false));
                    peer.ChannelId = newId;
                    break;
                }

                case ControlMessageType.ChannelJoin when msg.ChannelId is int targetCh:
                {
                    if (!_channels.Any(c => c.ChannelId == targetCh) || peer.ChannelId == targetCh)
                        return;
                    peer.ChannelId = targetCh;
                    break;
                }

                case ControlMessageType.ChannelMovePeer when msg.TargetPeerId is ushort targetPeerId && msg.ChannelId is int targetCh:
                {
                    if (!peer.IsHost && targetPeerId != peer.PeerId)
                        return;
                    if (!_channels.Any(c => c.ChannelId == targetCh))
                        return;
                    if (!_peers.TryGetValue(targetPeerId, out var targetPeer) || targetPeer.ChannelId == targetCh)
                        return;
                    targetPeer.ChannelId = targetCh;
                    break;
                }

                case ControlMessageType.ChannelRename when msg.ChannelId is int renameCh:
                {
                    if (!peer.IsHost && renameCh == 1)
                        return;
                    int idx = _channels.FindIndex(c => c.ChannelId == renameCh);
                    if (idx < 0)
                        return;
                    string name = NormalizeChannelName(msg.ChannelName, _channels[idx].Name);
                    if (name == _channels[idx].Name)
                        return;
                    _channels[idx] = _channels[idx] with { Name = name };
                    break;
                }

                case ControlMessageType.ChannelDelete when msg.ChannelId is int delCh:
                {
                    if (!peer.IsHost || delCh == 1)
                        return;
                    int idx = _channels.FindIndex(c => c.ChannelId == delCh);
                    if (idx < 0)
                        return;
                    _channels.RemoveAt(idx);
                    foreach (var p in _peers.Values)
                    {
                        if (p.ChannelId == delCh)
                            p.ChannelId = 1;
                    }
                    break;
                }

                default:
                    return;
            }

            channelsSnapshot = _channels.ToList();
            peersSnapshot = _peers.Values.OrderBy(p => p.PeerId).Select(p => p.ToPeerInfo()).ToList();
        }

        if (channelsSnapshot != null && peersSnapshot != null)
            await BroadcastControlAsync(ControlMessage.CreateChannelsUpdated(channelsSnapshot, peersSnapshot), excludePeerId: 0).ConfigureAwait(false);
    }

    public static string NormalizeChannelName(string? name, string fallback)
    {
        if (string.IsNullOrWhiteSpace(name))
            return fallback;
        string cleaned = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (cleaned.Length == 0)
            return fallback;
        return cleaned.Length <= 28 ? cleaned : cleaned[..28].TrimEnd();
    }

    private Task HandleSoundboardAsync(ConnectedPeer peer, SoundboardClipPacket clip)
    {
        if (string.IsNullOrWhiteSpace(clip.AudioBase64) || clip.AudioBase64.Length > 360_000)
            return Task.CompletedTask;

        string fmt = (clip.Format ?? string.Empty).Trim().TrimStart('.').ToLowerInvariant();
        if (fmt is not ("wav" or "mp3" or "ogg" or "m4a"))
            return Task.CompletedTask;

        if (!peer.TryAcquireSoundboardSlot())
            return Task.CompletedTask;

        var sanitized = clip with
        {
            FromPeerId = peer.PeerId,
            FromNickname = peer.Nickname,
            Format = fmt,
            ClipName = string.IsNullOrWhiteSpace(clip.ClipName) ? "Звук" : clip.ClipName.Trim()[..Math.Min(40, clip.ClipName.Trim().Length)]
        };

        int senderChannel = peer.ChannelId;
        CancellationToken ct;
        try { ct = _cts?.Token ?? CancellationToken.None; }
        catch (ObjectDisposedException) { return Task.CompletedTask; }

        var msg = ControlMessage.CreateSoundboardPlay(sanitized);
        var sends = _peers
            .Where(kvp => kvp.Key != peer.PeerId && kvp.Value.ChannelId == senderChannel)
            .Select(kvp => SendToPeerAsync(kvp.Value, msg, ct))
            .ToArray();
        return Task.WhenAll(sends);
    }

    private Task HandleStreamAnnotationAsync(ConnectedPeer peer, StreamAnnotationPacket packet)
    {
        if (!_streams.ContainsKey(packet.StreamPeerId))
            return Task.CompletedTask;

        if (packet.Points is not { Length: >= 2 and <= 128 } pts || (pts.Length & 1) != 0)
            return Task.CompletedTask;

        if (!peer.TryAcquireAnnotationSlot())
            return Task.CompletedTask;

        var cleanPts = new float[pts.Length];
        for (int i = 0; i < pts.Length; i++)
        {
            float v = pts[i];
            if (!float.IsFinite(v))
                return Task.CompletedTask;
            cleanPts[i] = MathF.Round(Math.Clamp(v, 0f, 1f), 4);
        }

        string color = NormalizeHexColor(packet.ColorHex);
        var sanitized = new StreamAnnotationPacket(
            StreamPeerId: packet.StreamPeerId,
            FromPeerId: peer.PeerId,
            FromNickname: peer.Nickname,
            ColorHex: color,
            Points: cleanPts);

        return BroadcastControlAsync(ControlMessage.CreateStreamAnnotation(sanitized), excludePeerId: peer.PeerId);
    }

    private static string NormalizeHexColor(string? hex)
    {
        if (!string.IsNullOrWhiteSpace(hex))
        {
            string s = hex.Trim();
            if (s.Length == 7 && s[0] == '#')
            {
                bool valid = true;
                for (int i = 1; i < 7; i++)
                {
                    char c = s[i];
                    if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
                    {
                        valid = false;
                        break;
                    }
                }
                if (valid)
                    return s;
            }
        }
        return "#FF3B30";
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

            if (!VoicePacketCodec.TryPeekEncryptedHeader(result.Buffer, out ushort senderId, out uint sessionToken))
                continue;

            if (!_peers.TryGetValue(senderId, out var sender) || sender.IsHost || sender.SessionToken != sessionToken)
                continue;

            if (!sender.TryDecryptVoice(result.Buffer, out var packet))
                continue;

            sender.UdpEndPoint = result.RemoteEndPoint;
            sender.Touch();

            if (packet.IsKeepalive)
                continue;

            ForwardVoiceToOthers(sender.PeerId, packet with { SessionToken = 0 });
        }
    }

    private void ForwardVoiceToOthers(ushort senderPeerId, VoicePacket parsedPacket)
    {
        int senderChannel = _peers.TryGetValue(senderPeerId, out var sender) ? sender.ChannelId : 1;
        foreach (var kvp in _peers)
        {
            if (kvp.Key == senderPeerId)
                continue;

            var target = kvp.Value;
            if (target.ChannelId != senderChannel)
                continue;

            if (target.IsHost)
            {
                try { target.LocalVoiceSink?.Invoke(parsedPacket); }
                catch { /* A failing local sink must not stop the UDP receive loop */ }
            }
            else if (target.UdpEndPoint is IPEndPoint ep && _udpClient != null)
            {
                byte[]? encrypted = target.TryEncryptVoice(parsedPacket);
                if (encrypted != null)
                    _ = SendUdpDatagramAsync(_udpClient, encrypted, encrypted.Length, ep);
            }
        }
    }

    private static async Task SendUdpDatagramAsync(UdpClient udp, byte[] datagram, int length, IPEndPoint ep)
    {
        try
        {
            await udp.SendAsync(datagram, length, ep).ConfigureAwait(false);
        }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
    }

    private async Task WatchdogLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(1000, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }

            long now = Environment.TickCount64;
            foreach (var kvp in _peers)
            {
                if (!kvp.Value.IsHost && now - kvp.Value.LastSeenMs > PeerWatchdogTimeoutMs)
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

    private static Task SendToPeerAsync(ConnectedPeer peer, ControlMessage message, CancellationToken ct)
    {
        if (peer.IsHost)
        {
            try { peer.LocalControlSink?.Invoke(message); }
            catch { /* A failing local sink must not break the server loops */ }
            return Task.CompletedTask;
        }

        if (peer.Outbound == null)
            return Task.CompletedTask;

        // Enqueue non-blockingly so a slow peer never stalls broadcasts to everyone else.
        // Reserve half of the bounded queue for critical messages so bursts of volatile state
        // updates (e.g. rapid mute toggles or typing indicators) can never fill the queue and
        // disconnect healthy peers when a critical message (like PeerJoined) arrives next.
        bool isVolatile = message.Type is ControlMessageType.PeerMuteChanged or
            ControlMessageType.PeerTyping or
            ControlMessageType.MusicState or
            ControlMessageType.PeerStreamChanged;
        if (isVolatile && peer.Outbound.Reader.CanCount && peer.Outbound.Reader.Count >= ControlQueueCapacity / 2)
            return Task.CompletedTask;

        if (!peer.Outbound.Writer.TryWrite(message))
        {
            if (isVolatile)
                return Task.CompletedTask;

            peer.Outbound.Writer.TryComplete();
            peer.Tcp?.Dispose();
        }
        return Task.CompletedTask;
    }

    private static async Task PeerWriteLoopAsync(ConnectedPeer peer, CancellationToken ct)
    {
        if (peer.Stream == null || peer.Outbound == null)
            return;

        try
        {
            await foreach (var message in peer.Outbound.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(ControlWriteTimeout);
                await ControlFraming.WriteAsync(peer.Stream, message, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (IOException) { }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
        catch (OperationCanceledException) { }
        finally
        {
            peer.Outbound.Writer.TryComplete();
            try { peer.Tcp?.Dispose(); } catch { }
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

    private string AllocateUniqueNicknameLocked(string? requested, string fallback, ushort excludePeerId)
    {
        string baseNick = NormalizeNickname(requested, fallback);
        if (!_peers.Values.Any(p => p.PeerId != excludePeerId && string.Equals(p.Nickname, baseNick, StringComparison.OrdinalIgnoreCase)))
            return baseNick;

        for (int suffixNum = 2; suffixNum < 1000; suffixNum++)
        {
            string suffix = $" ({suffixNum})";
            int maxBase = Math.Max(1, MaxNicknameLength - suffix.Length);
            string trimmedBase = baseNick.Length <= maxBase ? baseNick : baseNick[..maxBase].TrimEnd();
            string candidate = trimmedBase + suffix;
            if (!_peers.Values.Any(p => p.PeerId != excludePeerId && string.Equals(p.Nickname, candidate, StringComparison.OrdinalIgnoreCase)))
                return candidate;
        }

        return baseNick;
    }

    public static string? NormalizeAvatar(string? base64)
    {
        if (string.IsNullOrWhiteSpace(base64))
            return null;
        string trimmed = base64.Trim();
        return trimmed.Length <= MaxAvatarBase64Length ? trimmed : null;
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

    private static async Task TrySendRejected(Stream stream, string reason, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ControlWriteTimeout);
            await ControlFraming.WriteAsync(stream, ControlMessage.CreateJoinRejected(reason), timeout.Token).ConfigureAwait(false);
        }
        catch { /* Ignore */ }
    }

    internal static void ConfigureTcpKeepAlive(TcpClient tcp)
    {
        try
        {
            var s = tcp.Client;
            s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            s.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 10);
            s.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 2);
            s.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 5);
        }
        catch { /* Best effort on platforms/sockets that don't expose all TCP keepalive options */ }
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
            peer.DisposeVoiceCipher();
            peer.Tcp?.Dispose();
            foreach (var data in peer.DataConnections.Keys)
                data.Dispose();
        }

        _peers.Clear();
        foreach (var publisherId in _streams.Keys)
            EndStreamRelay(publisherId);
        _musicRelay.Dispose();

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
