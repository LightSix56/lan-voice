using LanVoice.Core.Protocol;

namespace LanVoice.Core.Session;

public sealed record LocalJoinResult(ushort PeerId, uint SessionToken, List<PeerInfo> Peers);

public interface ILocalServerBridge
{
    LocalJoinResult JoinLocal(string nickname, Action<ControlMessage> onControlMessage, Action<VoicePacket> onVoicePacket);
    void SendLocalControl(ControlMessage message);
    void SendLocalVoice(VoicePacket packet);
    void LeaveLocal();
}
