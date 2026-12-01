using System.Buffers.Binary;
using LanVoice.Core.Audio;

namespace LanVoice.Core.Protocol;

public readonly record struct VoicePacket(
    ushort PeerId,
    uint SessionToken,
    uint Sequence,
    uint TimestampSamples,
    ReadOnlyMemory<byte> OpusPayload)
{
    public bool IsKeepalive => OpusPayload.IsEmpty;
}

public static class VoicePacketCodec
{
    public static int Write(
        Span<byte> destination,
        ushort peerId,
        uint sessionToken,
        uint sequence,
        uint timestampSamples,
        ReadOnlySpan<byte> opusPayload)
    {
        if (peerId == 0)
            throw new ArgumentOutOfRangeException(nameof(peerId));
        if (opusPayload.Length > AudioConstants.MaxOpusPayloadBytes)
            throw new ArgumentOutOfRangeException(nameof(opusPayload));

        int totalLength = AudioConstants.VoiceHeaderBytes + opusPayload.Length;
        if (totalLength > AudioConstants.MaxUdpPacketBytes || destination.Length < totalLength)
            throw new ArgumentException("Destination buffer too small or packet too large.");

        BinaryPrimitives.WriteUInt16LittleEndian(destination[0..], AudioConstants.VoicePacketMagic);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[2..], peerId);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[4..], sessionToken);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[8..], sequence);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[12..], timestampSamples);
        opusPayload.CopyTo(destination[AudioConstants.VoiceHeaderBytes..]);
        return totalLength;
    }

    public static bool TryParse(ReadOnlySpan<byte> datagram, out VoicePacket packet)
    {
        packet = default;
        if (datagram.Length < AudioConstants.VoiceHeaderBytes || datagram.Length > AudioConstants.MaxUdpPacketBytes)
            return false;

        ushort magic = BinaryPrimitives.ReadUInt16LittleEndian(datagram[0..]);
        if (magic != AudioConstants.VoicePacketMagic)
            return false;

        ushort peerId = BinaryPrimitives.ReadUInt16LittleEndian(datagram[2..]);
        if (peerId == 0)
            return false;

        uint sessionToken = BinaryPrimitives.ReadUInt32LittleEndian(datagram[4..]);
        uint sequence = BinaryPrimitives.ReadUInt32LittleEndian(datagram[8..]);
        uint timestampSamples = BinaryPrimitives.ReadUInt32LittleEndian(datagram[12..]);

        int payloadLen = datagram.Length - AudioConstants.VoiceHeaderBytes;
        if (payloadLen > AudioConstants.MaxOpusPayloadBytes)
            return false;

        byte[] payloadCopy = payloadLen == 0 ? Array.Empty<byte>() : datagram[AudioConstants.VoiceHeaderBytes..].ToArray();
        packet = new VoicePacket(peerId, sessionToken, sequence, timestampSamples, payloadCopy);
        return true;
    }
}
