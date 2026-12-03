using System.Buffers.Binary;
using System.Security.Cryptography;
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

    public static int WriteEncrypted(
        Span<byte> destination,
        AesGcm gcm,
        bool isServerToClient,
        ushort peerId,
        uint sessionToken,
        uint sequence,
        uint timestampSamples,
        uint packetNonce,
        ReadOnlySpan<byte> opusPayload)
    {
        if (peerId == 0)
            throw new ArgumentOutOfRangeException(nameof(peerId));
        if (opusPayload.Length > AudioConstants.MaxOpusPayloadBytes)
            throw new ArgumentOutOfRangeException(nameof(opusPayload));

        int totalLength = AudioConstants.EncryptedVoiceOverheadBytes + opusPayload.Length;
        if (totalLength > AudioConstants.MaxUdpPacketBytes || destination.Length < totalLength)
            throw new ArgumentException("Destination buffer too small or packet too large.");

        var header = destination[..AudioConstants.EncryptedVoiceHeaderBytes];
        BinaryPrimitives.WriteUInt16LittleEndian(header[0..], AudioConstants.EncryptedVoicePacketMagic);
        BinaryPrimitives.WriteUInt16LittleEndian(header[2..], peerId);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], sessionToken);
        BinaryPrimitives.WriteUInt32LittleEndian(header[8..], sequence);
        BinaryPrimitives.WriteUInt32LittleEndian(header[12..], timestampSamples);
        BinaryPrimitives.WriteUInt32LittleEndian(header[16..], packetNonce);

        Span<byte> nonce = stackalloc byte[12];
        nonce[0] = isServerToClient ? (byte)1 : (byte)0;
        nonce[1] = 0;
        nonce[2] = 0;
        nonce[3] = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(nonce[4..], sessionToken);
        BinaryPrimitives.WriteUInt32LittleEndian(nonce[8..], packetNonce);

        var tag = destination.Slice(AudioConstants.EncryptedVoiceHeaderBytes, AudioConstants.EncryptedVoiceTagBytes);
        var ciphertext = destination.Slice(AudioConstants.EncryptedVoiceOverheadBytes, opusPayload.Length);
        gcm.Encrypt(nonce, opusPayload, ciphertext, tag, header);
        return totalLength;
    }

    public static bool TryPeekEncryptedHeader(
        ReadOnlySpan<byte> datagram,
        out ushort peerId,
        out uint sessionToken)
    {
        peerId = 0;
        sessionToken = 0;
        if (datagram.Length < AudioConstants.EncryptedVoiceOverheadBytes || datagram.Length > AudioConstants.MaxUdpPacketBytes)
            return false;

        ushort magic = BinaryPrimitives.ReadUInt16LittleEndian(datagram[0..]);
        if (magic != AudioConstants.EncryptedVoicePacketMagic)
            return false;

        peerId = BinaryPrimitives.ReadUInt16LittleEndian(datagram[2..]);
        if (peerId == 0)
            return false;

        sessionToken = BinaryPrimitives.ReadUInt32LittleEndian(datagram[4..]);
        return true;
    }

    public static bool TryDecrypt(
        ReadOnlySpan<byte> datagram,
        AesGcm gcm,
        bool isServerToClient,
        out VoicePacket packet)
    {
        packet = default;
        if (datagram.Length < AudioConstants.EncryptedVoiceOverheadBytes || datagram.Length > AudioConstants.MaxUdpPacketBytes)
            return false;

        var header = datagram[..AudioConstants.EncryptedVoiceHeaderBytes];
        ushort magic = BinaryPrimitives.ReadUInt16LittleEndian(header[0..]);
        if (magic != AudioConstants.EncryptedVoicePacketMagic)
            return false;

        ushort peerId = BinaryPrimitives.ReadUInt16LittleEndian(header[2..]);
        if (peerId == 0)
            return false;

        uint sessionToken = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
        uint sequence = BinaryPrimitives.ReadUInt32LittleEndian(header[8..]);
        uint timestampSamples = BinaryPrimitives.ReadUInt32LittleEndian(header[12..]);
        uint packetNonce = BinaryPrimitives.ReadUInt32LittleEndian(header[16..]);

        int payloadLen = datagram.Length - AudioConstants.EncryptedVoiceOverheadBytes;
        if (payloadLen > AudioConstants.MaxOpusPayloadBytes)
            return false;

        Span<byte> nonce = stackalloc byte[12];
        nonce[0] = isServerToClient ? (byte)1 : (byte)0;
        nonce[1] = 0;
        nonce[2] = 0;
        nonce[3] = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(nonce[4..], sessionToken);
        BinaryPrimitives.WriteUInt32LittleEndian(nonce[8..], packetNonce);

        var tag = datagram.Slice(AudioConstants.EncryptedVoiceHeaderBytes, AudioConstants.EncryptedVoiceTagBytes);
        var ciphertext = datagram.Slice(AudioConstants.EncryptedVoiceOverheadBytes, payloadLen);
        byte[] plaintext = payloadLen == 0 ? Array.Empty<byte>() : new byte[payloadLen];

        try
        {
            gcm.Decrypt(nonce, ciphertext, tag, plaintext, header);
        }
        catch (AuthenticationTagMismatchException)
        {
            return false;
        }

        packet = new VoicePacket(peerId, sessionToken, sequence, timestampSamples, plaintext);
        return true;
    }
}
