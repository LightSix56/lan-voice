namespace LanVoice.Core.Audio;

public static class AudioConstants
{
    public const int SampleRate = 48000;
    public const int Channels = 1;
    public const int FrameMs = 20;
    public const int FrameSamples = SampleRate * FrameMs / 1000; // 960
    public const int OpusBitrate = 32000;
    public const int DefaultPort = 7777;
    public const int MaxUdpPacketBytes = 1500;
    public const int VoiceHeaderBytes = 16;
    public const int EncryptedVoiceHeaderBytes = 20;
    public const int EncryptedVoiceTagBytes = 16;
    public const int EncryptedVoiceOverheadBytes = EncryptedVoiceHeaderBytes + EncryptedVoiceTagBytes; // 36
    public const int MaxOpusPayloadBytes = 1400;
    public const int MaxControlFrameBytes = 512 * 1024;
    public const int ProtocolVersion = 4;
    public const ushort VoicePacketMagic = 0x4C56; // "LV" (legacy)
    public const ushort EncryptedVoicePacketMagic = 0x4C57; // "LW" (AES-256-GCM)
}
