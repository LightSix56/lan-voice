using LanVoice.Core.Protocol;

namespace LanVoice.Core.Session;

public sealed record LocalJoinResult(
    ushort PeerId,
    uint SessionToken,
    List<PeerInfo> Peers,
    string RoomId = "",
    IReadOnlyList<ChatMessageInfo>? ChatHistory = null,
    IReadOnlyList<VoiceChannelInfo>? Channels = null);

public interface ILocalStreamPublisher : IDisposable
{
    bool IsActive { get; }
    /// <summary>Publishes a wrapped media frame (see MediaFrame).</summary>
    void PublishFrame(byte[] mediaFrame);
}

public interface ILocalServerBridge
{
    LocalJoinResult JoinLocal(string nickname, Action<ControlMessage> onControlMessage, Action<VoicePacket> onVoicePacket);
    void SendLocalControl(ControlMessage message);
    void SendLocalVoice(VoicePacket packet);
    void LeaveLocal();

    Task<ChatAttachment> UploadLocalFileAsync(string sourcePath, string? text, IProgress<long>? progress, CancellationToken ct,
        bool isSticker = false, long? replyToId = null);
    Stream OpenLocalFile(string fileId, out long size);
    ILocalStreamPublisher StartLocalStream();
    IDisposable SubscribeLocalStream(ushort publisherPeerId, Action<byte[]> onFrame, Action onEnded);
    IDisposable SubscribeLocalMusic(Action<byte[]> onOpusPacket);
}
