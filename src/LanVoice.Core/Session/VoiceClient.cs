using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using LanVoice.Core.Audio;
using LanVoice.Core.Protocol;

namespace LanVoice.Core.Session;

public sealed record ParticipantSnapshot(
    ushort PeerId,
    string Nickname,
    bool IsHost,
    bool IsMuted,
    bool IsSpeaking,
    float Volume,
    bool IsStreaming = false,
    int StreamViewers = 0);

public sealed partial class VoiceClient : IAsyncDisposable
{
    private sealed class RemotePeerAudioState : IDisposable
    {
        private readonly object _codecLock = new();
        private bool _disposed;

        public required ushort PeerId { get; init; }
        public required string Nickname { get; set; }
        public required bool IsHost { get; init; }
        public bool IsMuted { get; set; }
        public bool IsStreaming { get; set; }
        public int StreamViewers { get; set; }
        public float Volume { get; set; } = 1.0f;
        public long LastVoiceTickMs { get; set; } = -1;
        public JitterBuffer Jitter { get; } = new(prebufferFrames: 2, maxFrames: 8);
        public OpusCodec Decoder { get; } = new();
        public float[] ScratchFrame { get; } = new float[AudioConstants.FrameSamples];

        public bool DecodeFrame(byte[] payload) => DecodeCore(payload, decodeFec: false, plc: false);

        public bool DecodeFecFrame(byte[] nextPayload) => DecodeCore(nextPayload, decodeFec: true, plc: false);

        public bool DecodePlcFrame() => DecodeCore(ReadOnlySpan<byte>.Empty, decodeFec: false, plc: true);

        private bool DecodeCore(ReadOnlySpan<byte> payload, bool decodeFec, bool plc)
        {
            lock (_codecLock)
            {
                if (_disposed)
                    return false;

                try
                {
                    if (plc)
                        Decoder.DecodeConcealment(ScratchFrame);
                    else
                        Decoder.Decode(payload, ScratchFrame, decodeFec);
                    return true;
                }
                catch
                {
                    return false;
                }
            }
        }

        public void Dispose()
        {
            lock (_codecLock)
            {
                if (_disposed)
                    return;

                _disposed = true;
                Decoder.Dispose();
            }
        }
    }

    private readonly ConcurrentDictionary<ushort, RemotePeerAudioState> _remotePeers = new();
    private readonly VoiceActivityDetector _vad = new(thresholdPercent: 15, hangoverFrames: 13);
    private readonly OpusCodec _encoder = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly object _encodeLock = new();
    private readonly object _disconnectSync = new();
    private readonly SemaphoreSlim _tcpWriteLock = new(1, 1);

    private ILocalServerBridge? _localBridge;
    private TcpClient? _tcp;
    private NetworkStream? _tcpStream;
    private UdpClient? _udp;
    private IPEndPoint? _remoteUdpEndPoint;
    private IPAddress? _dataBindAddress;
    private IPAddress? _dataHostAddress;
    private int _dataPort;
    private volatile bool _isLocalStreaming;
    private volatile int _localStreamViewers;
    private readonly HashSet<long> _seenChatIds = new();
    private CancellationTokenSource? _cts;
    private Task? _tcpReadTask;
    private Task? _udpReadTask;
    private Task? _keepaliveTask;
    private Task? _disconnectTask;

    private uint _sessionToken;
    private uint _txSequence;
    private uint _txTimestamp;
    private long _lastPongMs;
    private long _lastUdpSentMs;
    private volatile bool _isConnected;
    private volatile bool _intentionalDisconnect;
    private volatile bool _isMuted;
    private volatile bool _isDeafened;
    private volatile bool _isLocalSpeaking;
    private volatile int _rttMs;
    private string _localNickname = "Я";
    private bool _localIsHost;
    private bool _encoderDisposed;
    private volatile bool _pushToTalkEnabled;
    private volatile bool _pushToTalkPressed;
    private int _pttTailFrames;

    /// <summary>Frames (20 ms each) still transmitted after the push-to-talk key is released.</summary>
    public const int PushToTalkReleaseTailFrames = 10;

    /// <summary>When true the microphone is sent only while <see cref="PushToTalkPressed"/> is set (VAD is bypassed).</summary>
    public bool PushToTalkEnabled
    {
        get => _pushToTalkEnabled;
        set => _pushToTalkEnabled = value;
    }

    public bool PushToTalkPressed
    {
        get => _pushToTalkPressed;
        set
        {
            if (_pushToTalkPressed && !value)
                Volatile.Write(ref _pttTailFrames, PushToTalkReleaseTailFrames);
            _pushToTalkPressed = value;
        }
    }

    public event Action? ParticipantsChanged;
    public event Action<int>? RttUpdated;
    public event Action<string>? Disconnected;
    public event Action<ChatMessageInfo>? ChatMessageReceived;
    /// <summary>A message was edited, reacted to or deleted (IsDeleted = true).</summary>
    public event Action<ChatMessageInfo>? ChatMessageUpdated;
    /// <summary>Someone else is typing (peer id, nickname).</summary>
    public event Action<ushort, string>? PeerTyping;

    public ushort LocalPeerId { get; private set; }

    /// <summary>Identifier of the room (server instance) we are connected to.</summary>
    public string RoomId { get; private set; } = "";
    public bool IsConnected => _isConnected;
    public bool IsMuted => _isMuted;
    public bool IsDeafened => _isDeafened;
    public int RttMs => _rttMs;
    public float LocalMicLevelPercent { get; private set; }
    public bool IsLocalSpeaking => _isLocalSpeaking;

    public int VadThresholdPercent
    {
        get => _vad.ThresholdPercent;
        set => _vad.ThresholdPercent = Math.Clamp(value, 0, 100);
    }

    public Task ConnectLocalAsync(RoomServer server, string nickname, CancellationToken ct = default)
    {
        EnsureDisconnected();
        _intentionalDisconnect = false;
        lock (_disconnectSync)
        {
            _disconnectTask = null;
        }

        _localBridge = server;
        _localNickname = RoomServer.NormalizeNickname(nickname, "Хост");
        _localIsHost = true;
        _txSequence = 0;
        _txTimestamp = 0;
        _isLocalStreaming = false;
        lock (_seenChatIds) _seenChatIds.Clear();

        var result = server.JoinLocal(_localNickname, OnLocalControlReceived, OnVoicePacketReceived);
        LocalPeerId = result.PeerId;
        _sessionToken = result.SessionToken;
        RoomId = result.RoomId;
        SyncPeerList(result.Peers);
        _isConnected = true;
        if (_isMuted)
            server.SendLocalControl(ControlMessage.CreateMuteState(true));
        ParticipantsChanged?.Invoke();
        return Task.CompletedTask;
    }

    public async Task ConnectRemoteAsync(
        IPAddress bindAddress,
        IPAddress hostAddress,
        int port,
        string nickname,
        CancellationToken ct = default)
    {
        EnsureDisconnected();
        _intentionalDisconnect = false;
        lock (_disconnectSync)
        {
            _disconnectTask = null;
        }

        _localNickname = RoomServer.NormalizeNickname(nickname, "Гость");
        _localIsHost = false;
        _txSequence = 0;
        _txTimestamp = 0;
        _isLocalStreaming = false;
        lock (_seenChatIds) _seenChatIds.Clear();

        var tcp = new TcpClient(new IPEndPoint(bindAddress, 0)) { NoDelay = true };
        var udp = new UdpClient(new IPEndPoint(bindAddress, 0));
        if (OperatingSystem.IsWindows())
        {
            try { udp.Client.IOControl((IOControlCode)(-1744830452), [0, 0, 0, 0], null); }
            catch { }
        }

        try
        {
            using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectTimeout.CancelAfter(TimeSpan.FromSeconds(5));

            await tcp.ConnectAsync(hostAddress, port, connectTimeout.Token).ConfigureAwait(false);
            var stream = tcp.GetStream();

            await ControlFraming.WriteAsync(stream, ControlMessage.CreateJoinRequest(_localNickname), connectTimeout.Token).ConfigureAwait(false);
            var reply = await ControlFraming.ReadAsync(stream, connectTimeout.Token).ConfigureAwait(false);

            if (reply == null)
                throw new InvalidOperationException("Хост закрыл соединение до ответа.");
            if (reply.Type == ControlMessageType.JoinRejected)
                throw new InvalidOperationException(reply.Reason ?? "Подключение отклонено хостом.");
            if (reply.Type != ControlMessageType.JoinAccepted || !reply.PeerId.HasValue || !reply.SessionToken.HasValue)
                throw new InvalidOperationException("Некорректный ответ от хоста.");

            _tcp = tcp;
            _tcpStream = stream;
            _udp = udp;
            _remoteUdpEndPoint = new IPEndPoint(hostAddress, port);
            _dataBindAddress = bindAddress;
            _dataHostAddress = hostAddress;
            _dataPort = port;
            LocalPeerId = reply.PeerId.Value;
            _sessionToken = reply.SessionToken.Value;
            RoomId = reply.RoomId ?? "";
            _lastPongMs = _clock.ElapsedMilliseconds;
            _lastUdpSentMs = 0;

            if (reply.Peers != null)
                SyncPeerList(reply.Peers);

            _isConnected = true;
            _cts = new CancellationTokenSource();
            var token = _cts.Token;

            SendUdpKeepalive();
            if (_isMuted)
                await SendControlAsync(ControlMessage.CreateMuteState(true), token).ConfigureAwait(false);

            _tcpReadTask = Task.Run(() => RemoteTcpLoopAsync(token), token);
            _udpReadTask = Task.Run(() => RemoteUdpLoopAsync(token), token);
            _keepaliveTask = Task.Run(() => RemoteKeepaliveLoopAsync(token), token);

            ParticipantsChanged?.Invoke();
        }
        catch
        {
            tcp.Dispose();
            udp.Dispose();
            throw;
        }
    }

    public async Task SetMutedAsync(bool muted)
    {
        _isMuted = muted;
        if (muted)
        {
            _vad.Reset();
            _isLocalSpeaking = false;
        }

        if (_isConnected)
            await SendControlAsync(ControlMessage.CreateMuteState(muted), CancellationToken.None).ConfigureAwait(false);

        ParticipantsChanged?.Invoke();
    }

    public void SetDeafened(bool deafened)
    {
        _isDeafened = deafened;
        // Reset on both transitions: frames queued while deafened would otherwise
        // be played back late, adding latency until the talkspurt ends.
        foreach (var peer in _remotePeers.Values)
            peer.Jitter.Reset();
    }

    public void SetPeerVolume(ushort peerId, float volume)
    {
        if (_remotePeers.TryGetValue(peerId, out var state))
            state.Volume = Math.Clamp(volume, 0f, 2f);
    }

    public IReadOnlyList<ParticipantSnapshot> GetParticipants()
    {
        long now = _clock.ElapsedMilliseconds;
        var list = new List<ParticipantSnapshot>(_remotePeers.Count + 1);

        if (_isConnected)
        {
            list.Add(new ParticipantSnapshot(
                LocalPeerId,
                _localNickname,
                _localIsHost,
                _isMuted,
                _isLocalSpeaking && !_isMuted,
                1.0f,
                _isLocalStreaming,
                _isLocalStreaming ? _localStreamViewers : 0));
        }

        foreach (var peer in _remotePeers.Values.OrderBy(p => p.PeerId))
        {
            bool speaking = !peer.IsMuted && peer.LastVoiceTickMs >= 0 && (now - peer.LastVoiceTickMs) < 300;
            list.Add(new ParticipantSnapshot(
                peer.PeerId,
                peer.Nickname,
                peer.IsHost,
                peer.IsMuted,
                speaking,
                peer.Volume,
                peer.IsStreaming,
                peer.IsStreaming ? peer.StreamViewers : 0));
        }

        return list;
    }

    public void SubmitCaptureFrame(ReadOnlySpan<float> mono48kSamples)
    {
        if (mono48kSamples.Length != AudioConstants.FrameSamples)
            throw new ArgumentException($"Expected {AudioConstants.FrameSamples} samples.", nameof(mono48kSamples));

        float level = VoiceActivityDetector.ComputeLevelPercent(mono48kSamples);
        LocalMicLevelPercent = level;

        if (!_isConnected || _isMuted)
        {
            _isLocalSpeaking = false;
            return;
        }

        bool active;
        if (_pushToTalkEnabled)
        {
            active = _pushToTalkPressed;
            if (!active && Volatile.Read(ref _pttTailFrames) > 0)
            {
                Interlocked.Decrement(ref _pttTailFrames);
                active = true;
            }
        }
        else
        {
            active = _vad.ProcessFrame(mono48kSamples);
        }
        _isLocalSpeaking = active;
        if (!active)
            return;

        Span<byte> opusBuf = stackalloc byte[AudioConstants.MaxOpusPayloadBytes];
        int encodedLen;
        uint seq;
        uint ts;
        lock (_encodeLock)
        {
            if (_encoderDisposed)
                return;

            encodedLen = _encoder.Encode(mono48kSamples, opusBuf);
            seq = _txSequence++;
            ts = _txTimestamp;
            _txTimestamp += AudioConstants.FrameSamples;
        }

        SendVoiceFrame(seq, ts, opusBuf[..encodedLen]);
    }

    public void ReadMixedOutputFrame(Span<float> mono48kSamples)
    {
        if (mono48kSamples.Length != AudioConstants.FrameSamples)
            throw new ArgumentException($"Expected {AudioConstants.FrameSamples} samples.", nameof(mono48kSamples));

        if (!_isConnected || _isDeafened)
        {
            mono48kSamples.Clear();
            return;
        }

        var activeInputs = new List<MixerInput>(_remotePeers.Count);
        foreach (var peer in _remotePeers.Values)
        {
            var pop = peer.Jitter.PopNext();
            switch (pop.Status)
            {
                case JitterPopStatus.Frame when pop.Payload != null:
                    if (peer.DecodeFrame(pop.Payload))
                        activeInputs.Add(new MixerInput(peer.ScratchFrame, peer.Volume));
                    break;

                case JitterPopStatus.MissingWithFec when pop.NextPayloadForFec != null:
                    if (peer.DecodeFecFrame(pop.NextPayloadForFec))
                        activeInputs.Add(new MixerInput(peer.ScratchFrame, peer.Volume));
                    break;

                case JitterPopStatus.Missing:
                    if (peer.DecodePlcFrame())
                        activeInputs.Add(new MixerInput(peer.ScratchFrame, peer.Volume));
                    break;
            }
        }

        AudioMixer.MixInto(mono48kSamples, activeInputs);
    }

    private void SendVoiceFrame(uint seq, uint ts, ReadOnlySpan<byte> opusPayload)
    {
        _lastUdpSentMs = _clock.ElapsedMilliseconds;

        if (_localBridge != null)
        {
            var packet = new VoicePacket(LocalPeerId, _sessionToken, seq, ts, opusPayload.ToArray());
            _localBridge.SendLocalVoice(packet);
            return;
        }

        if (_udp == null || _remoteUdpEndPoint == null)
            return;

        byte[] datagram = new byte[AudioConstants.VoiceHeaderBytes + opusPayload.Length];
        VoicePacketCodec.Write(datagram, LocalPeerId, _sessionToken, seq, ts, opusPayload);
        try
        {
            _ = _udp.SendAsync(datagram, datagram.Length, _remoteUdpEndPoint);
        }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
    }

    private void SendUdpKeepalive()
    {
        if (_udp == null || _remoteUdpEndPoint == null)
            return;

        _lastUdpSentMs = _clock.ElapsedMilliseconds;
        byte[] datagram = new byte[AudioConstants.VoiceHeaderBytes];
        VoicePacketCodec.Write(datagram, LocalPeerId, _sessionToken, 0, 0, ReadOnlySpan<byte>.Empty);
        try
        {
            _ = _udp.SendAsync(datagram, datagram.Length, _remoteUdpEndPoint);
        }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
    }

    private void OnLocalControlReceived(ControlMessage msg) => HandleControlMessage(msg);

    private void OnVoicePacketReceived(VoicePacket packet)
    {
        if (packet.PeerId == LocalPeerId || packet.IsKeepalive)
            return;

        if (_remotePeers.TryGetValue(packet.PeerId, out var peer))
        {
            peer.LastVoiceTickMs = _clock.ElapsedMilliseconds;
            if (!_isDeafened)
                peer.Jitter.Push(packet.Sequence, packet.OpusPayload.Span);
        }
    }

    private void HandleControlMessage(ControlMessage msg)
    {
        switch (msg.Type)
        {
            case ControlMessageType.PeerJoined when msg.Peer != null && msg.Peer.PeerId != LocalPeerId:
                UpsertRemotePeer(msg.Peer);
                ParticipantsChanged?.Invoke();
                break;

            case ControlMessageType.PeerLeft when msg.PeerId.HasValue:
                if (_remotePeers.TryRemove(msg.PeerId.Value, out var removed))
                {
                    removed.Dispose();
                    ParticipantsChanged?.Invoke();
                }
                break;

            case ControlMessageType.PeerMuteChanged when msg.PeerId.HasValue && msg.IsMuted.HasValue:
                if (_remotePeers.TryGetValue(msg.PeerId.Value, out var mutedPeer))
                {
                    mutedPeer.IsMuted = msg.IsMuted.Value;
                    ParticipantsChanged?.Invoke();
                }
                break;

            case ControlMessageType.ChatMessage when msg.Chat != null:
                bool isNew;
                lock (_seenChatIds) isNew = _seenChatIds.Add(msg.Chat.MessageId);
                if (isNew)
                    ChatMessageReceived?.Invoke(msg.Chat);
                break;

            case ControlMessageType.PeerStreamChanged when msg.PeerId.HasValue && msg.IsStreaming.HasValue:
                if (msg.PeerId.Value == LocalPeerId)
                {
                    _isLocalStreaming = msg.IsStreaming.Value;
                    _localStreamViewers = msg.ViewerCount ?? 0;
                    ParticipantsChanged?.Invoke();
                }
                else if (_remotePeers.TryGetValue(msg.PeerId.Value, out var streamingPeer))
                {
                    streamingPeer.IsStreaming = msg.IsStreaming.Value;
                    streamingPeer.StreamViewers = msg.ViewerCount ?? 0;
                    ParticipantsChanged?.Invoke();
                }
                break;

            case ControlMessageType.ChatUpdated when msg.Chat != null:
                ChatMessageUpdated?.Invoke(msg.Chat);
                break;

            case ControlMessageType.PeerTyping when msg.PeerId is ushort typingId && typingId != LocalPeerId:
                if (_remotePeers.TryGetValue(typingId, out var typingPeer))
                    PeerTyping?.Invoke(typingId, typingPeer.Nickname);
                break;

            case ControlMessageType.Pong when msg.ClientTicksMs.HasValue:
                _lastPongMs = _clock.ElapsedMilliseconds;
                _rttMs = (int)Math.Max(0, _lastPongMs - msg.ClientTicksMs.Value);
                RttUpdated?.Invoke(_rttMs);
                break;
        }
    }

    private void SyncPeerList(List<PeerInfo> peers)
    {
        foreach (var p in peers)
        {
            if (p.PeerId == LocalPeerId)
                continue;

            UpsertRemotePeer(p);
        }
    }

    private void UpsertRemotePeer(PeerInfo p)
    {
        // A peer may be announced twice (in the JoinAccepted list and by a concurrent PeerJoined):
        // update the existing state instead of replacing it, so its decoder and jitter buffer survive.
        if (_remotePeers.TryGetValue(p.PeerId, out var existing))
        {
            existing.Nickname = p.Nickname;
            existing.IsMuted = p.IsMuted;
            existing.IsStreaming = p.IsStreaming;
            existing.StreamViewers = p.StreamViewers;
            return;
        }

        var created = new RemotePeerAudioState
        {
            PeerId = p.PeerId,
            Nickname = p.Nickname,
            IsHost = p.IsHost,
            IsMuted = p.IsMuted,
            IsStreaming = p.IsStreaming,
            StreamViewers = p.StreamViewers
        };

        if (!_remotePeers.TryAdd(p.PeerId, created))
            created.Dispose();
    }

    private async Task RemoteTcpLoopAsync(CancellationToken ct)
    {
        string reason = "Соединение с хостом разорвано.";
        try
        {
            while (!ct.IsCancellationRequested && _tcpStream != null)
            {
                var msg = await ControlFraming.ReadAsync(_tcpStream, ct).ConfigureAwait(false);
                if (msg == null)
                    break;

                HandleControlMessage(msg);
            }
        }
        catch (OperationCanceledException) { return; }
        catch (IOException) { }
        catch (SocketException) { }
        catch (InvalidDataException) { reason = "Ошибка протокола от хоста."; }

        if (!_intentionalDisconnect && !ct.IsCancellationRequested)
        {
            _ = Task.Run(() => DisconnectInternalAsync(notifyReason: reason));
        }
    }

    private async Task RemoteUdpLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _udp != null)
        {
            UdpReceiveResult res;
            try
            {
                res = await _udp.ReceiveAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { continue; }

            // Only the room host relays voice: datagrams from any other source are ignored,
            // otherwise anyone on the network could inject audio.
            if (_remoteUdpEndPoint == null || !res.RemoteEndPoint.Equals(_remoteUdpEndPoint))
                continue;

            if (VoicePacketCodec.TryParse(res.Buffer, out var packet))
                OnVoicePacketReceived(packet);
        }
    }

    private async Task RemoteKeepaliveLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(1500, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }

            long now = _clock.ElapsedMilliseconds;
            if (now - _lastPongMs > 6000)
            {
                if (!_intentionalDisconnect && !ct.IsCancellationRequested)
                    _ = Task.Run(() => DisconnectInternalAsync("Таймаут соединения с хостом (> 6 сек)."));
                break;
            }

            await SendControlAsync(ControlMessage.CreatePing(now), ct).ConfigureAwait(false);

            if (now - _lastUdpSentMs >= 2000)
                SendUdpKeepalive();
        }
    }

    private async Task SendControlAsync(ControlMessage message, CancellationToken ct)
    {
        if (_localBridge != null)
        {
            _localBridge.SendLocalControl(message);
            return;
        }

        if (_tcpStream == null)
            return;

        try
        {
            await _tcpWriteLock.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            await ControlFraming.WriteAsync(_tcpStream, message, ct).ConfigureAwait(false);
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        catch (OperationCanceledException) { }
        finally
        {
            try { _tcpWriteLock.Release(); }
            catch (ObjectDisposedException) { }
        }
    }

    public async Task DisconnectAsync()
    {
        _intentionalDisconnect = true;

        if (_isConnected)
        {
            using var leaveCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            await SendControlAsync(ControlMessage.CreateLeave(), leaveCts.Token).ConfigureAwait(false);
        }

        await DisconnectInternalAsync(notifyReason: null).ConfigureAwait(false);
    }

    private Task DisconnectInternalAsync(string? notifyReason)
    {
        lock (_disconnectSync)
        {
            _disconnectTask ??= RunDisconnectAsync(notifyReason);
            return _disconnectTask;
        }
    }

    private async Task RunDisconnectAsync(string? notifyReason)
    {
        if (!_isConnected && _cts == null && _localBridge == null)
            return;

        _isConnected = false;
        _isLocalSpeaking = false;

        _localBridge?.LeaveLocal();
        _localBridge = null;

        _cts?.Cancel();
        _tcpStream?.Dispose();
        _tcp?.Dispose();
        _udp?.Dispose();

        var tasks = new[] { _tcpReadTask, _udpReadTask, _keepaliveTask }
            .OfType<Task>()
            .ToArray();

        try { await Task.WhenAll(tasks).ConfigureAwait(false); }
        catch { /* Expected */ }

        _cts?.Dispose();
        _cts = null;
        _tcpReadTask = null;
        _udpReadTask = null;
        _keepaliveTask = null;
        _tcp = null;
        _tcpStream = null;
        _udp = null;

        foreach (var peer in _remotePeers.Values)
            peer.Dispose();
        _remotePeers.Clear();

        ParticipantsChanged?.Invoke();
        if (!string.IsNullOrEmpty(notifyReason))
            Disconnected?.Invoke(notifyReason);
    }

    private void EnsureDisconnected()
    {
        if (_isConnected)
            throw new InvalidOperationException("VoiceClient is already connected.");
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);
        lock (_encodeLock)
        {
            if (!_encoderDisposed)
            {
                _encoderDisposed = true;
                _encoder.Dispose();
            }
        }
        _tcpWriteLock.Dispose();
    }
}
