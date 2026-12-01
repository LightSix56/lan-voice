using LanVoice.Core.Protocol;

namespace LanVoice.Core.Session;

public sealed record LocalJoinResult(ushort PeerId, uint SessionToken, List<PeerInfo> Peers);

public interface ILocalStreamPublisher : IDisposable
{
    bool IsActive { get; }
    void PublishFrame(byte[] jpegFrame);
}

public interface ILocalServerBridge
{
    LocalJoinResult JoinLocal(string nickname, Action<ControlMessage> onControlMessage, Action<VoicePacket> onVoicePacket);
    void SendLocalControl(ControlMessage message);
    void SendLocalVoice(VoicePacket packet);
    void LeaveLocal();

    Task<ChatAttachment> UploadLocalFileAsync(string sourcePath, string? text, IProgress<long>? progress, CancellationToken ct);
    Stream OpenLocalFile(string fileId, out long size);
    ILocalStreamPublisher StartLocalStream();
    IDisposable SubscribeLocalStream(ushort publisherPeerId, Action<byte[]> onFrame, Action onEnded);
}
