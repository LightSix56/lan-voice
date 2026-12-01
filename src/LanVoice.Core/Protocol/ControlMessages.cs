using System.Buffers.Binary;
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
    Leave
}

public sealed record PeerInfo(ushort PeerId, string Nickname, bool IsHost, bool IsMuted);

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
    string? Reason = null)
{
    public static ControlMessage CreateJoinRequest(string nickname) =>
        new(ControlMessageType.JoinRequest, ProtocolVersion: AudioConstants.ProtocolVersion, Nickname: nickname);

    public static ControlMessage CreateJoinAccepted(ushort peerId, uint sessionToken, List<PeerInfo> peers) =>
        new(ControlMessageType.JoinAccepted, PeerId: peerId, SessionToken: sessionToken, Peers: peers);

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
}

public static class ControlFraming
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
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

    private static async Task<int> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(total), ct).ConfigureAwait(false);
            if (n == 0)
                return total;
            total += n;
        }
        return total;
    }
}
