using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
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
    int StreamViewers = 0,
    string? AvatarBase64 = null,
    string? EndpointIp = null,
    int ChannelId = 1);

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
        public string? AvatarBase64 { get; set; }
        public string? EndpointIp { get; set; }
        public int ChannelId { get; set; } = 1;
        public float Volume { get; set; } = 1.0f;
        public long LastVoiceTickMs { get; set; } = -1;
        public JitterBuffer Jitter { get; } = new();
        public OpusCodec Decoder { get; } = new();
        public VoiceAutoGain AutoGain { get; } = new();
        public float[] ScratchFrame { get; } = new float[AudioConstants.FrameSamples];
        private readonly float[] _driftScratch = new float[AudioConstants.FrameSamples];

        public bool DecodeFrame(byte[] payload) => DecodeCore(payload, decodeFec: false, plc: false);

        public bool DecodeDriftTrimmedFrame(byte[] payload, byte[] trimmedNextPayload)
        {
            lock (_codecLock)
            {
                if (_disposed)
                    return false;

                try
                {
                    Decoder.Decode(payload, ScratchFrame, decodeFec: false);
                    Decoder.Decode(trimmedNextPayload, _driftScratch, decodeFec: false);
                    float inv = 1f / ScratchFrame.Length;
                    for (int i = 0; i < ScratchFrame.Length; i++)
                    {
                        float t = (i + 1) * inv;
                        ScratchFrame[i] = ScratchFrame[i] * (1f - t) + _driftScratch[i] * t;
                    }
                    return true;
                }
                catch
                {
                    return false;
                }
            }
        }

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

    private const int VadPreRollFrames = 2;
    private const long HostKeepaliveTimeoutMs = 18_000;
    private static readonly TimeSpan ControlWriteTimeout = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<ushort, RemotePeerAudioState> _remotePeers = new();
    private readonly VoiceActivityDetector _vad = new(thresholdPercent: 15, hangoverFrames: 20);
    private readonly OpusCodec _encoder = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly object _encodeLock = new();
    private readonly object _mixLock = new();
    private readonly object _disconnectSync = new();
    private readonly SemaphoreSlim _tcpWriteLock = new(1, 1);
    private readonly List<MixerInput> _mixInputs = new(16);
    private readonly float[][] _vadPreRoll = [new float[AudioConstants.FrameSamples], new float[AudioConstants.FrameSamples]];
    private int _vadPreRollCount;
    private int _vadPreRollWrite;
    private bool _wasVadActive;

    private ILocalServerBridge? _localBridge;
    private TcpClient? _tcp;
    private Stream? _tcpStream;
    private UdpClient? _udp;
    private IPEndPoint? _remoteUdpEndPoint;
    private IPAddress? _dataBindAddress;
    private IPAddress? _dataHostAddress;
    private int _dataPort;
    private string? _roomPassword;
    private readonly object _voiceCipherLock = new();
    private readonly VoiceReplayWindow _s2cReplayWindow = new();
    private AesGcm? _voiceGcm;
    private uint _c2sVoiceNonce;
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
    private long _lastServerActivityMs;
    private long _lastUdpSentMs;
    private volatile bool _isConnected;
    private volatile bool _intentionalDisconnect;
    private volatile bool _isMuted;
    private volatile bool _isDeafened;
    private volatile bool _isLocalSpeaking;
    private volatile int _rttMs;
    private readonly object _channelLock = new();
    private List<VoiceChannelInfo> _channels = [new VoiceChannelInfo(1, "Основной", IsDefault: true)];
    private volatile int _localChannelId = 1;
    private string _localNickname = "Я";
    private string? _localAvatarBase64;
    private string? _localEndpointIp;
    private bool _localIsHost;
    private bool _encoderDisposed;
    private volatile bool _pushToTalkEnabled;
    private volatile bool _pushToTalkPressed;
    private int _pttTailFrames;
    private volatile bool _autoGainEnabled = true;
    private volatile int _autoGainTargetPercent = 100;

    /// <summary>When true, each remote participant's decoded voice is automatically leveled toward <see cref="AutoGainTargetPercent"/>.</summary>
    public bool AutoGainEnabled
    {
        get => _autoGainEnabled;
        set => _autoGainEnabled = value;
    }

    /// <summary>Target loudness for automatic voice leveling (50..250%, default 100%).</summary>
    public int AutoGainTargetPercent
    {
        get => _autoGainTargetPercent;
        set => _autoGainTargetPercent = Math.Clamp(value, 50, 250);
    }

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
    /// <summary>Room music player state updated by the host.</summary>
    public event Action<MusicStateInfo>? MusicStateReceived;
    /// <summary>Another peer triggered a soundboard clip.</summary>
    public event Action<SoundboardClipPacket>? SoundboardPlayed;
    /// <summary>Voice channels list or channel memberships changed.</summary>
    public event Action? ChannelsChanged;
    /// <summary>Another peer drew a temporary annotation line over a live stream.</summary>
    public event Action<StreamAnnotationPacket>? StreamAnnotationReceived;

    public ushort LocalPeerId { get; private set; }
    public int LocalChannelId => _localChannelId;

    public IReadOnlyList<VoiceChannelInfo> GetChannels()
    {
        lock (_channelLock)
            return _channels.ToList();
    }

    public Task CreateChannelAsync(string? name)
    {
        EnsureConnectedForChat();
        return SendControlAsync(ControlMessage.CreateChannelCreate(name), CancellationToken.None);
    }

    public Task RenameChannelAsync(int channelId, string name)
    {
        EnsureConnectedForChat();
        return SendControlAsync(ControlMessage.CreateChannelRename(channelId, name), CancellationToken.None);
    }

    public Task DeleteChannelAsync(int channelId)
    {
        EnsureConnectedForChat();
        return SendControlAsync(ControlMessage.CreateChannelDelete(channelId), CancellationToken.None);
    }

    public Task JoinChannelAsync(int channelId)
    {
        EnsureConnectedForChat();
        return SendControlAsync(ControlMessage.CreateChannelJoin(channelId), CancellationToken.None);
    }

    public Task MovePeerToChannelAsync(ushort targetPeerId, int channelId)
    {
        EnsureConnectedForChat();
        return SendControlAsync(ControlMessage.CreateChannelMovePeer(targetPeerId, channelId), CancellationToken.None);
    }

    public Task SendStreamAnnotationAsync(ushort streamPeerId, string colorHex, float[] points)
    {
        if (!IsConnected || points is not { Length: >= 2 })
            return Task.CompletedTask;
        var pkt = new StreamAnnotationPacket(streamPeerId, LocalPeerId, string.Empty, colorHex, points);
        return SendControlAsync(ControlMessage.CreateStreamAnnotation(pkt), CancellationToken.None);
    }

    /// <summary>Identifier of the room (server instance) we are connected to.</summary>
    public string RoomId { get; private set; } = "";
    /// <summary>Latest app version offered by the remote host (null when hosting locally or host has no release).</summary>
    public string? HostAppVersion { get; private set; }
    /// <summary>Size in bytes of the LanVoice.exe update offered by the remote host.</summary>
    public long? HostAppUpdateSize { get; private set; }
    /// <summary>SHA-256 hex digest of the LanVoice.exe update offered by the remote host.</summary>
    public string? HostAppUpdateSha256 { get; private set; }
    public bool IsConnected => _isConnected;
    public bool IsMuted => _isMuted;
    public bool IsDeafened => _isDeafened;
    public int RttMs => _rttMs;
    public float LocalMicLevelPercent { get; private set; }
    public bool IsLocalSpeaking => _isLocalSpeaking;

    public string? LocalAvatarBase64 => _localAvatarBase64;

    public async Task SetLocalAvatarAsync(string? avatarBase64)
    {
        _localAvatarBase64 = RoomServer.NormalizeAvatar(avatarBase64);
        if (_isConnected)
            await SendControlAsync(ControlMessage.CreateAvatarUpdate(_localAvatarBase64), CancellationToken.None).ConfigureAwait(false);
        ParticipantsChanged?.Invoke();
    }

    public int VadThresholdPercent
    {
        get => _vad.ThresholdPercent;
        set => _vad.ThresholdPercent = Math.Clamp(value, 0, 100);
    }

    public async Task ConnectLocalAsync(RoomServer server, string nickname, CancellationToken ct = default)
    {
        await AwaitPendingDisconnectAsync().ConfigureAwait(false);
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
        HostAppVersion = null;
        HostAppUpdateSize = null;
        HostAppUpdateSha256 = null;
        var selfInfo = result.Peers.FirstOrDefault(p => p.PeerId == LocalPeerId);
        if (selfInfo != null)
            _localNickname = selfInfo.Nickname;
        _localChannelId = 1;
        lock (_channelLock)
            _channels = result.Channels?.ToList() ?? [new VoiceChannelInfo(1, "Основной", IsDefault: true)];
        _localEndpointIp = server.BindAddress.ToString();
        SyncPeerList(result.Peers);
        _isConnected = true;
        if (result.ChatHistory != null)
        {
            foreach (var chat in result.ChatHistory)
                OnLocalControlReceived(ControlMessage.CreateChatMessage(chat));
        }
        if (_isMuted)
            server.SendLocalControl(ControlMessage.CreateMuteState(true));
        if (!string.IsNullOrEmpty(_localAvatarBase64))
            server.SendLocalControl(ControlMessage.CreateAvatarUpdate(_localAvatarBase64));
        ChannelsChanged?.Invoke();
        ParticipantsChanged?.Invoke();
    }

    public Task ConnectRemoteAsync(
        IPAddress bindAddress,
        IPAddress hostAddress,
        int port,
        string nickname,
        CancellationToken ct = default) =>
        ConnectRemoteAsync(bindAddress, hostAddress, port, nickname, password: null, ct);

    public async Task ConnectRemoteAsync(
        IPAddress bindAddress,
        IPAddress hostAddress,
        int port,
        string nickname,
        string? password,
        CancellationToken ct = default)
    {
        await AwaitPendingDisconnectAsync().ConfigureAwait(false);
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
        _c2sVoiceNonce = 0;
        _isLocalStreaming = false;
        lock (_seenChatIds) _seenChatIds.Clear();

        var tcp = BindTcpClient(bindAddress);
        tcp.NoDelay = true;
        RoomServer.ConfigureTcpKeepAlive(tcp);
        var udp = BindUdpClient(bindAddress);
        ConfigureVoiceUdpSocket(udp);
        if (OperatingSystem.IsWindows())
        {
            try { udp.Client.IOControl((IOControlCode)(-1744830452), [0, 0, 0, 0], null); }
            catch { }
        }

        EncryptedRecordStream? secureStream = null;
        AesGcm? voiceGcm = null;
        try
        {
            using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectTimeout.CancelAfter(TimeSpan.FromSeconds(10));

            await tcp.ConnectAsync(hostAddress, port, connectTimeout.Token).ConfigureAwait(false);
            var rawStream = tcp.GetStream();
            secureStream = await SecureTransport.HandshakeClientAsync(rawStream, password, connectTimeout.Token).ConfigureAwait(false);

            await ControlFraming.WriteAsync(secureStream, ControlMessage.CreateJoinRequest(_localNickname, _localAvatarBase64), connectTimeout.Token).ConfigureAwait(false);
            var reply = await ControlFraming.ReadAsync(secureStream, connectTimeout.Token).ConfigureAwait(false);

            if (reply == null)
                throw new InvalidOperationException("Хост закрыл соединение до ответа.");
            if (reply.Type == ControlMessageType.JoinRejected)
                throw new InvalidOperationException(reply.Reason ?? "Подключение отклонено хостом.");
            if (reply.Type != ControlMessageType.JoinAccepted || !reply.PeerId.HasValue || !reply.SessionToken.HasValue || string.IsNullOrEmpty(reply.VoiceKey))
                throw new InvalidOperationException("Некорректный ответ от хоста.");

            byte[] voiceKeyBytes = Convert.FromBase64String(reply.VoiceKey);
            if (voiceKeyBytes.Length != SecureTransport.KeyBytes)
                throw new InvalidOperationException("Некорректный ключ шифрования голоса.");
            voiceGcm = new AesGcm(voiceKeyBytes, AudioConstants.EncryptedVoiceTagBytes);
            CryptographicOperations.ZeroMemory(voiceKeyBytes);

            _tcp = tcp;
            _tcpStream = secureStream;
            _udp = udp;
            _remoteUdpEndPoint = new IPEndPoint(hostAddress, port);
            _dataBindAddress = bindAddress;
            _dataHostAddress = hostAddress;
            _dataPort = port;
            _roomPassword = password;
            lock (_voiceCipherLock)
            {
                _voiceGcm?.Dispose();
                _voiceGcm = voiceGcm;
                _s2cReplayWindow.Reset();
                voiceGcm = null;
            }
            LocalPeerId = reply.PeerId.Value;
            _sessionToken = reply.SessionToken.Value;
            RoomId = reply.RoomId ?? "";
            HostAppVersion = reply.AppVersion;
            HostAppUpdateSize = reply.AppUpdateSize;
            HostAppUpdateSha256 = reply.AppUpdateSha256;
            if (reply.Peers?.FirstOrDefault(p => p.PeerId == LocalPeerId) is { } assignedSelf)
                _localNickname = assignedSelf.Nickname;
            _localChannelId = 1;
            lock (_channelLock)
                _channels = reply.Channels?.ToList() ?? [new VoiceChannelInfo(1, "Основной", IsDefault: true)];
            _localEndpointIp = bindAddress.ToString();
            _lastPongMs = _clock.ElapsedMilliseconds;
            Volatile.Write(ref _lastServerActivityMs, _lastPongMs);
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

            ChannelsChanged?.Invoke();
            ParticipantsChanged?.Invoke();
        }
        catch
        {
            voiceGcm?.Dispose();
            secureStream?.Dispose();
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
            state.Volume = Math.Clamp(volume, 0f, 10f);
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
                _isLocalStreaming ? _localStreamViewers : 0,
                _localAvatarBase64,
                _localEndpointIp,
                _localChannelId));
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
                peer.IsStreaming ? peer.StreamViewers : 0,
                peer.AvatarBase64,
                peer.EndpointIp,
                peer.ChannelId));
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
            lock (_encodeLock)
            {
                _vadPreRollCount = 0;
                _wasVadActive = false;
            }
            _isLocalSpeaking = false;
            return;
        }

        if (_pushToTalkEnabled)
        {
            bool pttActive = _pushToTalkPressed;
            if (!pttActive && Volatile.Read(ref _pttTailFrames) > 0)
            {
                Interlocked.Decrement(ref _pttTailFrames);
                pttActive = true;
            }
            _isLocalSpeaking = pttActive;
            if (!pttActive)
                return;

            EncodeAndSendFrame(mono48kSamples);
            return;
        }

        bool active = _vad.ProcessFrame(mono48kSamples);
        _isLocalSpeaking = active;

        if (!active)
        {
            lock (_encodeLock)
            {
                mono48kSamples.CopyTo(_vadPreRoll[_vadPreRollWrite]);
                _vadPreRollWrite = (_vadPreRollWrite + 1) % VadPreRollFrames;
                if (_vadPreRollCount < VadPreRollFrames)
                    _vadPreRollCount++;
                _wasVadActive = false;
            }
            return;
        }

        // Flush up to 2 pre-roll frames on speech onset so soft initial syllables are not clipped.
        int preRollToFlush = 0;
        Span<float> pre0 = stackalloc float[AudioConstants.FrameSamples];
        Span<float> pre1 = stackalloc float[AudioConstants.FrameSamples];
        lock (_encodeLock)
        {
            if (!_wasVadActive && _vadPreRollCount > 0)
            {
                preRollToFlush = _vadPreRollCount;
                int oldest = (_vadPreRollWrite - _vadPreRollCount + VadPreRollFrames) % VadPreRollFrames;
                _vadPreRoll[oldest].AsSpan().CopyTo(pre0);
                if (preRollToFlush > 1)
                    _vadPreRoll[(oldest + 1) % VadPreRollFrames].AsSpan().CopyTo(pre1);
                _vadPreRollCount = 0;
            }
            _wasVadActive = true;
        }

        if (preRollToFlush >= 1)
            EncodeAndSendFrame(pre0);
        if (preRollToFlush >= 2)
            EncodeAndSendFrame(pre1);

        EncodeAndSendFrame(mono48kSamples);
    }

    private void EncodeAndSendFrame(ReadOnlySpan<float> mono48kSamples)
    {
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

        lock (_mixLock)
        {
            bool autoGain = _autoGainEnabled;
            int targetPercent = _autoGainTargetPercent;
            _mixInputs.Clear();
            foreach (var peer in _remotePeers.Values)
            {
                var pop = peer.Jitter.PopNext();
                bool decoded = pop.Status switch
                {
                    JitterPopStatus.Frame when pop.Payload != null && pop.DriftTrimmedPayload != null => peer.DecodeDriftTrimmedFrame(pop.Payload, pop.DriftTrimmedPayload),
                    JitterPopStatus.Frame when pop.Payload != null => peer.DecodeFrame(pop.Payload),
                    JitterPopStatus.MissingWithFec when pop.NextPayloadForFec != null => peer.DecodeFecFrame(pop.NextPayloadForFec),
                    JitterPopStatus.Missing => peer.DecodePlcFrame(),
                    _ => false
                };

                if (decoded)
                {
                    if (autoGain)
                        peer.AutoGain.ProcessInPlace(peer.ScratchFrame, targetPercent);
                    _mixInputs.Add(new MixerInput(peer.ScratchFrame, peer.Volume));
                }
            }

            AudioMixer.MixInto(mono48kSamples, _mixInputs);
        }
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

        byte[]? datagram = TryEncryptOutgoingVoice(seq, ts, opusPayload);
        if (datagram != null)
            _ = SendUdpDatagramAsync(_udp, datagram, datagram.Length, _remoteUdpEndPoint);
    }

    private void SendUdpKeepalive()
    {
        if (_udp == null || _remoteUdpEndPoint == null)
            return;

        _lastUdpSentMs = _clock.ElapsedMilliseconds;
        byte[]? datagram = TryEncryptOutgoingVoice(0, 0, ReadOnlySpan<byte>.Empty);
        if (datagram != null)
            _ = SendUdpDatagramAsync(_udp, datagram, datagram.Length, _remoteUdpEndPoint);
    }

    private byte[]? TryEncryptOutgoingVoice(uint seq, uint ts, ReadOnlySpan<byte> opusPayload)
    {
        lock (_voiceCipherLock)
        {
            if (_voiceGcm == null)
                return null;
            uint nonce = Interlocked.Increment(ref _c2sVoiceNonce);
            byte[] datagram = new byte[AudioConstants.EncryptedVoiceOverheadBytes + opusPayload.Length];
            VoicePacketCodec.WriteEncrypted(
                datagram, _voiceGcm, isServerToClient: false,
                LocalPeerId, _sessionToken, seq, ts, nonce, opusPayload);
            return datagram;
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

            case ControlMessageType.PeerAvatarChanged when msg.PeerId.HasValue:
                if (_remotePeers.TryGetValue(msg.PeerId.Value, out var avatarPeer))
                {
                    avatarPeer.AvatarBase64 = RoomServer.NormalizeAvatar(msg.AvatarBase64);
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

            case ControlMessageType.MusicState when msg.MusicState != null:
                MusicStateReceived?.Invoke(msg.MusicState);
                break;

            case ControlMessageType.SoundboardPlay when msg.Soundboard != null:
                SoundboardPlayed?.Invoke(msg.Soundboard);
                break;

            case ControlMessageType.StreamAnnotation when msg.StreamAnnotation != null:
                StreamAnnotationReceived?.Invoke(msg.StreamAnnotation);
                break;

            case ControlMessageType.ChannelsUpdated:
                if (msg.Channels != null)
                {
                    lock (_channelLock)
                        _channels = msg.Channels.ToList();
                }
                if (msg.Peers != null)
                {
                    int prevLocal = _localChannelId;
                    foreach (var p in msg.Peers)
                    {
                        if (p.PeerId == LocalPeerId)
                            _localChannelId = p.ChannelId;
                        else if (_remotePeers.TryGetValue(p.PeerId, out var remote))
                            remote.ChannelId = p.ChannelId;
                    }
                    if (_localChannelId != prevLocal)
                    {
                        // Flush audio buffers immediately when moving to another voice channel.
                        foreach (var r in _remotePeers.Values)
                            r.Jitter.Reset();
                    }
                }
                ChannelsChanged?.Invoke();
                ParticipantsChanged?.Invoke();
                break;
        }
    }

    private void SyncPeerList(List<PeerInfo> peers)
    {
        foreach (var p in peers)
        {
            if (p.PeerId == LocalPeerId)
            {
                _localChannelId = p.ChannelId;
                continue;
            }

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
            existing.AvatarBase64 = p.AvatarBase64;
            existing.EndpointIp = p.EndpointIp ?? existing.EndpointIp;
            existing.ChannelId = p.ChannelId;
            return;
        }

        var created = new RemotePeerAudioState
        {
            PeerId = p.PeerId,
            Nickname = p.Nickname,
            IsHost = p.IsHost,
            IsMuted = p.IsMuted,
            IsStreaming = p.IsStreaming,
            StreamViewers = p.StreamViewers,
            AvatarBase64 = p.AvatarBase64,
            EndpointIp = p.EndpointIp,
            ChannelId = p.ChannelId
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

                Volatile.Write(ref _lastServerActivityMs, _clock.ElapsedMilliseconds);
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

            // Only the room host relays voice: datagrams from any other source or with invalid AES-GCM tag are ignored.
            if (_remoteUdpEndPoint == null || !res.RemoteEndPoint.Equals(_remoteUdpEndPoint))
                continue;

            VoicePacket packet = default;
            bool decrypted;
            lock (_voiceCipherLock)
            {
                decrypted = _voiceGcm != null && VoicePacketCodec.TryDecrypt(res.Buffer, _voiceGcm, isServerToClient: true, _s2cReplayWindow, out packet);
            }
            if (decrypted && packet.SessionToken == _sessionToken)
            {
                Volatile.Write(ref _lastServerActivityMs, _clock.ElapsedMilliseconds);
                OnVoicePacketReceived(packet);
            }
        }
    }

    private async Task RemoteKeepaliveLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(1500, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }

            long now = _clock.ElapsedMilliseconds;
            if (now - Volatile.Read(ref _lastServerActivityMs) > HostKeepaliveTimeoutMs)
            {
                if (!_intentionalDisconnect && !ct.IsCancellationRequested)
                    _ = Task.Run(() => DisconnectInternalAsync("Таймаут соединения с хостом (> 18 сек)."));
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
            using var writeTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            writeTimeout.CancelAfter(ControlWriteTimeout);
            await ControlFraming.WriteAsync(_tcpStream, message, writeTimeout.Token).ConfigureAwait(false);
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
        _roomPassword = null;
        lock (_voiceCipherLock)
        {
            _voiceGcm?.Dispose();
            _voiceGcm = null;
        }

        foreach (var peer in _remotePeers.Values)
            peer.Dispose();
        _remotePeers.Clear();

        ParticipantsChanged?.Invoke();
        if (!string.IsNullOrEmpty(notifyReason))
            Disconnected?.Invoke(notifyReason);
    }

    internal static TcpClient BindTcpClient(IPAddress bindAddress)
    {
        try
        {
            return new TcpClient(new IPEndPoint(bindAddress, 0));
        }
        catch (SocketException)
        {
            int start = 30000 + Random.Shared.Next(0, 10000);
            for (int i = 0; i < 200; i++)
            {
                int port = 30000 + ((start - 30000 + i) % 18000);
                try { return new TcpClient(new IPEndPoint(bindAddress, port)); }
                catch (SocketException) { }
            }
            throw;
        }
    }

    private static UdpClient BindUdpClient(IPAddress bindAddress)
    {
        try
        {
            return new UdpClient(new IPEndPoint(bindAddress, 0));
        }
        catch (SocketException)
        {
            int start = 30000 + Random.Shared.Next(0, 10000);
            for (int i = 0; i < 200; i++)
            {
                int port = 30000 + ((start - 30000 + i) % 18000);
                try { return new UdpClient(new IPEndPoint(bindAddress, port)); }
                catch (SocketException) { }
            }
            throw;
        }
    }

    private static void ConfigureVoiceUdpSocket(UdpClient udp)
    {
        try
        {
            udp.Client.ReceiveBufferSize = 256 * 1024;
            udp.Client.SendBufferSize = 256 * 1024;
        }
        catch { }
    }

    private async Task AwaitPendingDisconnectAsync()
    {
        Task? pending;
        lock (_disconnectSync)
            pending = _disconnectTask;

        if (pending != null)
        {
            try { await pending.ConfigureAwait(false); }
            catch { }
        }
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
