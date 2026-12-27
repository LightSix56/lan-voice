using System.Buffers.Binary;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using LanVoice.Core.Audio;

namespace LanVoice.Core.Protocol;

public enum ControlMessageType
{
    JoinRequest,
    JoinAccepted,
    JoinRejected,
    PeerJoined,
    PeerLeft,
    MuteState,
    PeerMuteChanged,
    Ping,
    Pong,
    Leave,

    // Chat (control channel)
    ChatSend,
    ChatMessage,

    // Screen sharing state (control channel)
    PeerStreamChanged,

    // Chat v3: edits, deletions, reactions, typing indicator
    ChatEdit,
    ChatDelete,
    ChatReact,
    ChatUpdated,
    Typing,
    PeerTyping,

    // Data channel handshake (separate TCP connection to the same port)
    DataHello,
    DataAccepted,
    DataRejected,
    UploadComplete,

    // Avatars (control channel)
    AvatarUpdate,
    PeerAvatarChanged,

    // v5: Pinned messages, soundboard, shared room music
    ChatPin,
    SoundboardPlay,
    MusicCommand,
    MusicState,

    // v5.2: Multiple voice channels (Discord-style)
    ChannelCreate,
    ChannelRename,
    ChannelDelete,
    ChannelJoin,
    ChannelMovePeer,
    ChannelsUpdated,

    // Ephemeral drawing annotations over live streams
    StreamAnnotation
}

public enum DataPurpose
{
    Upload,
    Download,
    StreamPublish,
    StreamSubscribe,
    AppUpdate,
    AppUpdateCheck,
    MusicSubscribe,
    MusicUpload
}

public sealed record PeerInfo(
    ushort PeerId,
    string Nickname,
    bool IsHost,
    bool IsMuted,
    bool IsStreaming = false,
    int StreamViewers = 0,
    string? AvatarBase64 = null,
    string? EndpointIp = null,
    int ChannelId = 1);

public sealed record VoiceChannelInfo(
    int ChannelId,
    string Name,
    bool IsDefault = false);

public sealed record ChatAttachment(string FileId, string FileName, long FileSize, bool IsImage, bool IsSticker = false);

public sealed record ChatReaction(string Emoji, List<ushort> PeerIds);

public sealed record ChatMessageInfo(
    long MessageId,
    ushort FromPeerId,
    string Nickname,
    string Text,
    long TimestampUnixMs,
    ChatAttachment? Attachment = null,
    long? ReplyToId = null,
    bool IsEdited = false,
    bool IsDeleted = false,
    List<ChatReaction>? Reactions = null,
    bool IsPinned = false);

public sealed record MusicTrackInfo(
    string TrackId,
    string Title,
    string AddedBy,
    double DurationSeconds,
    string? SourceUrl = null);

public sealed record MusicStateInfo(
    bool IsPlaying,
    bool IsPaused,
    MusicTrackInfo? CurrentTrack,
    double PositionSeconds,
    List<MusicTrackInfo> Queue,
    bool IsWaveEnabled = false,
    bool IsLiveWindowCapture = false);

public sealed record SoundboardClipPacket(
    string ClipName,
    string FromNickname,
    ushort FromPeerId,
    string AudioBase64,
    string Format);

public sealed record StreamAnnotationPacket(
    ushort StreamPeerId,
    ushort FromPeerId,
    string FromNickname,
    string ColorHex,
    float[] Points);

public sealed record ControlMessage(
    ControlMessageType Type,
    int? ProtocolVersion = null,
    string? Nickname = null,
    ushort? PeerId = null,
    uint? SessionToken = null,
    List<PeerInfo>? Peers = null,
    PeerInfo? Peer = null,
    bool? IsMuted = null,
    long? ClientTicksMs = null,
    string? Reason = null,
    string? Text = null,
    ChatMessageInfo? Chat = null,
    DataPurpose? Purpose = null,
    string? FileId = null,
    string? FileName = null,
    long? FileSize = null,
    ushort? TargetPeerId = null,
    bool? IsStreaming = null,
    long? MessageId = null,
    long? ReplyToId = null,
    string? Emoji = null,
    bool? IsSticker = null,
    int? ViewerCount = null,
    string? RoomId = null,
    string? VoiceKey = null,
    string? AvatarBase64 = null,
    string? AppVersion = null,
    long? AppUpdateSize = null,
    string? AppUpdateSha256 = null,
    bool? IsPinned = null,
    string? MusicAction = null,
    string? MusicTarget = null,
    MusicStateInfo? MusicState = null,
    SoundboardClipPacket? Soundboard = null,
    int? ChannelId = null,
    string? ChannelName = null,
    List<VoiceChannelInfo>? Channels = null,
    StreamAnnotationPacket? StreamAnnotation = null)
{
    public static ControlMessage CreateJoinRequest(string nickname, string? avatarBase64 = null) =>
        new(ControlMessageType.JoinRequest, ProtocolVersion: AudioConstants.ProtocolVersion, Nickname: nickname, AvatarBase64: avatarBase64);

    public static ControlMessage CreateAvatarUpdate(string? avatarBase64) =>
        new(ControlMessageType.AvatarUpdate, AvatarBase64: avatarBase64 ?? string.Empty);

    public static ControlMessage CreatePeerAvatarChanged(ushort peerId, string? avatarBase64) =>
        new(ControlMessageType.PeerAvatarChanged, PeerId: peerId, AvatarBase64: avatarBase64 ?? string.Empty);

    public static ControlMessage CreateJoinAccepted(ushort peerId, uint sessionToken, List<PeerInfo> peers, string? roomId = null, string? voiceKey = null, string? appVersion = null, long? appUpdateSize = null, List<VoiceChannelInfo>? channels = null, string? appUpdateSha256 = null) =>
        new(ControlMessageType.JoinAccepted, PeerId: peerId, SessionToken: sessionToken, Peers: peers, RoomId: roomId, VoiceKey: voiceKey, AppVersion: appVersion, AppUpdateSize: appUpdateSize, AppUpdateSha256: appUpdateSha256, Channels: channels);

    public static ControlMessage CreateJoinRejected(string reason) =>
        new(ControlMessageType.JoinRejected, Reason: reason);

    public static ControlMessage CreatePeerJoined(PeerInfo peer) =>
        new(ControlMessageType.PeerJoined, Peer: peer);

    public static ControlMessage CreatePeerLeft(ushort peerId) =>
        new(ControlMessageType.PeerLeft, PeerId: peerId);

    public static ControlMessage CreateMuteState(bool isMuted) =>
        new(ControlMessageType.MuteState, IsMuted: isMuted);

    public static ControlMessage CreatePeerMuteChanged(ushort peerId, bool isMuted) =>
        new(ControlMessageType.PeerMuteChanged, PeerId: peerId, IsMuted: isMuted);

    public static ControlMessage CreatePing(long clientTicksMs) =>
        new(ControlMessageType.Ping, ClientTicksMs: clientTicksMs);

    public static ControlMessage CreatePong(long clientTicksMs) =>
        new(ControlMessageType.Pong, ClientTicksMs: clientTicksMs);

    public static ControlMessage CreateLeave() =>
        new(ControlMessageType.Leave);

    public static ControlMessage CreateChatSend(string text, long? replyToId = null) =>
        new(ControlMessageType.ChatSend, Text: text, ReplyToId: replyToId);

    public static ControlMessage CreateChatEdit(long messageId, string text) =>
        new(ControlMessageType.ChatEdit, MessageId: messageId, Text: text);

    public static ControlMessage CreateChatDelete(long messageId) =>
        new(ControlMessageType.ChatDelete, MessageId: messageId);

    public static ControlMessage CreateChatReact(long messageId, string emoji) =>
        new(ControlMessageType.ChatReact, MessageId: messageId, Emoji: emoji);

    public static ControlMessage CreateChatUpdated(ChatMessageInfo chat) =>
        new(ControlMessageType.ChatUpdated, Chat: chat);

    public static ControlMessage CreateTyping() =>
        new(ControlMessageType.Typing);

    public static ControlMessage CreatePeerTyping(ushort peerId) =>
        new(ControlMessageType.PeerTyping, PeerId: peerId);

    public static ControlMessage CreateChatMessage(ChatMessageInfo chat) =>
        new(ControlMessageType.ChatMessage, Chat: chat);

    public static ControlMessage CreatePeerStreamChanged(ushort peerId, bool isStreaming, int viewerCount = 0) =>
        new(ControlMessageType.PeerStreamChanged, PeerId: peerId, IsStreaming: isStreaming, ViewerCount: viewerCount);

    public static ControlMessage CreateDataHello(
        DataPurpose purpose,
        ushort peerId,
        uint sessionToken,
        string? fileId = null,
        string? fileName = null,
        long? fileSize = null,
        ushort? targetPeerId = null,
        string? text = null,
        bool isSticker = false,
        long? replyToId = null) =>
        new(ControlMessageType.DataHello,
            ProtocolVersion: AudioConstants.ProtocolVersion,
            Purpose: purpose,
            PeerId: peerId,
            SessionToken: sessionToken,
            FileId: fileId,
            FileName: fileName,
            FileSize: fileSize,
            TargetPeerId: targetPeerId,
            Text: text,
            IsSticker: isSticker ? true : null,
            ReplyToId: replyToId);

    public static ControlMessage CreateDataAccepted(string? fileId = null, long? fileSize = null, string? appVersion = null, string? appUpdateSha256 = null) =>
        new(ControlMessageType.DataAccepted, FileId: fileId, FileSize: fileSize, AppVersion: appVersion, AppUpdateSha256: appUpdateSha256);

    public static ControlMessage CreateDataRejected(string reason) =>
        new(ControlMessageType.DataRejected, Reason: reason);

    public static ControlMessage CreateUploadComplete(string fileId) =>
        new(ControlMessageType.UploadComplete, FileId: fileId);

    public static ControlMessage CreateChatPin(long messageId) =>
        new(ControlMessageType.ChatPin, MessageId: messageId);

    public static ControlMessage CreateSoundboardPlay(SoundboardClipPacket clip) =>
        new(ControlMessageType.SoundboardPlay, Soundboard: clip);

    public static ControlMessage CreateMusicCommand(string action, string? target = null) =>
        new(ControlMessageType.MusicCommand, MusicAction: action, MusicTarget: target);

    public static ControlMessage CreateMusicState(MusicStateInfo state) =>
        new(ControlMessageType.MusicState, MusicState: state);

    public static ControlMessage CreateChannelCreate(string? name) =>
        new(ControlMessageType.ChannelCreate, ChannelName: name);

    public static ControlMessage CreateChannelRename(int channelId, string name) =>
        new(ControlMessageType.ChannelRename, ChannelId: channelId, ChannelName: name);

    public static ControlMessage CreateChannelDelete(int channelId) =>
        new(ControlMessageType.ChannelDelete, ChannelId: channelId);

    public static ControlMessage CreateChannelJoin(int channelId) =>
        new(ControlMessageType.ChannelJoin, ChannelId: channelId);

    public static ControlMessage CreateChannelMovePeer(ushort targetPeerId, int channelId) =>
        new(ControlMessageType.ChannelMovePeer, TargetPeerId: targetPeerId, ChannelId: channelId);

    public static ControlMessage CreateChannelsUpdated(List<VoiceChannelInfo> channels, List<PeerInfo> peers) =>
        new(ControlMessageType.ChannelsUpdated, Channels: channels, Peers: peers);

    public static ControlMessage CreateStreamAnnotation(StreamAnnotationPacket annotation) =>
        new(ControlMessageType.StreamAnnotation, StreamAnnotation: annotation);
}

public static class ControlFraming
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // Not embedded in HTML: keep Cyrillic as raw UTF-8 instead of \uXXXX escapes (3x smaller).
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };

    public static async Task WriteAsync(Stream stream, ControlMessage message, CancellationToken ct)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);
        if (payload.Length > AudioConstants.MaxControlFrameBytes)
            throw new InvalidDataException($"Control frame exceeds {AudioConstants.MaxControlFrameBytes} bytes.");

        byte[] framed = new byte[4 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(framed, payload.Length);
        payload.CopyTo(framed, 4);
        await stream.WriteAsync(framed, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static async Task<ControlMessage?> ReadAsync(Stream stream, CancellationToken ct)
    {
        byte[] lenBuf = new byte[4];
        int read = await ReadExactAsync(stream, lenBuf, ct).ConfigureAwait(false);
        if (read < lenBuf.Length)
            return null;

        int length = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
        if (length <= 0 || length > AudioConstants.MaxControlFrameBytes)
            throw new InvalidDataException($"Invalid control frame length: {length}.");

        byte[] payload = new byte[length];
        int payloadRead = await ReadExactAsync(stream, payload, ct).ConfigureAwait(false);
        if (payloadRead < length)
            return null;

        try
        {
            return JsonSerializer.Deserialize<ControlMessage>(payload, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Malformed control message JSON.", ex);
        }
    }

    internal static async Task<int> ReadExactAsync(Stream stream, Memory<byte> buffer, CancellationToken ct)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer[total..], ct).ConfigureAwait(false);
            if (n == 0)
                return total;
            total += n;
        }
        return total;
    }
}

public enum MediaFrameKind : byte
{
    Video = 1,     // JPEG picture
    Audio = 2,     // Opus packet, 48 kHz stereo, 20 ms
    VideoH264 = 3  // [1 byte flags: bit0=keyframe][H.264 Annex-B access unit]
}

/// <summary>Screen-share payloads: one kind byte followed by the encoded data.</summary>
public static class MediaFrame
{
    public static byte[] Wrap(MediaFrameKind kind, ReadOnlySpan<byte> payload)
    {
        byte[] frame = new byte[payload.Length + 1];
        frame[0] = (byte)kind;
        payload.CopyTo(frame.AsSpan(1));
        return frame;
    }

    public static byte[] WrapH264(bool isKeyframe, ReadOnlySpan<byte> annexBAu)
    {
        byte[] frame = new byte[annexBAu.Length + 2];
        frame[0] = (byte)MediaFrameKind.VideoH264;
        frame[1] = isKeyframe ? (byte)1 : (byte)0;
        annexBAu.CopyTo(frame.AsSpan(2));
        return frame;
    }

    public static bool IsH264Keyframe(ReadOnlySpan<byte> frame) =>
        frame.Length >= 3 && frame[0] == (byte)MediaFrameKind.VideoH264 && (frame[1] & 1) != 0;

    public static bool TryUnwrapH264Payload(ReadOnlySpan<byte> payload, out bool isKeyframe, out ReadOnlySpan<byte> annexBAu)
    {
        if (payload.Length < 2)
        {
            isKeyframe = false;
            annexBAu = ReadOnlySpan<byte>.Empty;
            return false;
        }
        isKeyframe = (payload[0] & 1) != 0;
        annexBAu = payload[1..];
        return true;
    }

    public static bool TryGetKind(ReadOnlySpan<byte> frame, out MediaFrameKind kind)
    {
        kind = default;
        if (frame.Length < 2)
            return false;
        kind = (MediaFrameKind)frame[0];
        return kind is MediaFrameKind.Video or MediaFrameKind.Audio or MediaFrameKind.VideoH264;
    }
}

/// <summary>Binary length-prefixed frames used by the screen-sharing data channel.</summary>
public static class BinaryFraming
{
    public const int MaxFrameBytes = 8 * 1024 * 1024;

    public static async Task WriteFrameAsync(Stream stream, ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        if (frame.Length <= 0 || frame.Length > MaxFrameBytes)
            throw new ArgumentOutOfRangeException(nameof(frame), $"Frame size {frame.Length} is out of range.");

        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, frame.Length);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(frame, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <returns>The frame, or null when the stream ended cleanly before a new frame.</returns>
    public static async Task<byte[]?> ReadFrameAsync(Stream stream, CancellationToken ct)
    {
        byte[] header = new byte[4];
        int read = await ControlFraming.ReadExactAsync(stream, header, ct).ConfigureAwait(false);
        if (read == 0)
            return null;
        if (read < 4)
            throw new EndOfStreamException("Truncated frame header.");

        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > MaxFrameBytes)
            throw new InvalidDataException($"Invalid frame length: {length}.");

        byte[] frame = new byte[length];
        if (await ControlFraming.ReadExactAsync(stream, frame, ct).ConfigureAwait(false) < length)
            throw new EndOfStreamException("Truncated frame.");
        return frame;
    }
}
